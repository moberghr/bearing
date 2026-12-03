using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace Bearing.Persistence;

/// <summary>
/// How <c>bearing file.sql</c> reaches a Bearing window that is already open: a local pipe the window
/// listens on and the command (or a second <c>bearing-app</c>) writes the paths to.
/// <para>
/// <b>Why a second process must not simply open its own window.</b> Every open project writes its
/// <c>session.json</c> on the way out, and two processes holding the same project would each write their
/// own tab list over the other's — the last to quit wins, and the first one's tabs are gone. "Open in the
/// current project" is only true of the window the user is looking at, which is a running process, so the
/// request has to go there.
/// </para>
/// <para>
/// <b>Who can send.</b> <see cref="PipeOptions.CurrentUserOnly"/> on both ends: the OS refuses a client
/// running as anyone else, on Windows and on Unix alike. Within the user it is the same boundary as the CLI
/// (§1.11) — anything running as you — and what it can do is narrower: put a file in a tab. Nothing is run.
/// </para>
/// <para>
/// <b>One name per data directory</b>, not one per machine: a dev build (<c>BEARING_PROFILE</c>) and a test
/// redirecting <c>XDG_DATA_HOME</c> must not hand their files to the installed app's window, and two users on
/// one machine must not collide on a Unix socket path in <c>/tmp</c>.
/// </para>
/// </summary>
public static class ScriptOpenChannel
{
    /// <summary>First line of a request. Versioned so a newer command talking to an older window is
    /// told no, rather than having its paths misread.</summary>
    internal const string Hello = "bearing-open 1";

    /// <summary>
    /// First line of a request that names a connection, a database, or both: the connection line, the database
    /// line (each empty for none), then the paths as in version 1.
    /// <para>
    /// A new version rather than more lines in the old one, because a version 1 window reads every line
    /// after the hello as a path: it would have opened a file called <c>prod</c>, or — worse — opened the
    /// scripts and quietly dropped the connection. A window that predates this refuses the hello, opens
    /// nothing, and the command says so (<see cref="Delivery.NotAccepted"/>). A request naming neither is
    /// still sent as version 1, so an older window keeps working for plain <c>bearing file.sql</c>.
    /// </para>
    /// </summary>
    internal const string HelloWithConnection = "bearing-open 2";

    internal const string Accepted = "ok";

    /// <summary>The pipe name for this user and profile.</summary>
    public static string Name => NameFor(BearingPaths.DataDir);

    /// <summary>Pure: the name for a given data directory. Short, because a Unix socket path is capped
    /// at ~104 bytes and .NET puts this under <c>/tmp/CoreFxPipe_</c>.</summary>
    internal static string NameFor(string dataDirectory)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(dataDirectory)));
        return "bearing-" + Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>What became of a request.</summary>
    public enum Delivery
    {
        /// <summary>A window answered that it took it.</summary>
        Accepted,

        /// <summary>Nobody is listening: the app is not open. Start it.</summary>
        NoWindow,

        /// <summary>Something answered the pipe but did not say it took the request — a window older than
        /// this request's version, or one too busy to answer in time. It opened nothing of a version it does
        /// not know.</summary>
        NotAccepted,

        /// <summary>The request cannot be put on the wire intact (a line break in a path or a name). Nothing
        /// was sent; a launch, which takes its arguments whole, still can.</summary>
        Unsendable,
    }

    /// <summary>
    /// Hand <paramref name="paths"/> to a running window. True only when one answered that it took them;
    /// false — no window, an older window, or no answer in time — means the caller should start one.
    /// </summary>
    public static async Task<bool> TrySendAsync(
        IReadOnlyList<string> paths, string? pipeName = null, TimeSpan? timeout = null)
        => await SendAsync(new ScriptOpenRequest(paths), pipeName, timeout).ConfigureAwait(false) == Delivery.Accepted;

    /// <summary>
    /// Hand <paramref name="request"/> to a running window, and say what became of it.
    /// <para>
    /// Never throws: every failure here is either "nobody is listening", which is the ordinary case of the app
    /// not being open, or "somebody did not take it", which the caller decides about.
    /// </para>
    /// </summary>
    public static async Task<Delivery> SendAsync(
        ScriptOpenRequest request, string? pipeName = null, TimeSpan? timeout = null)
    {
        if (Encode(request) is not { } lines) return Delivery.Unsendable;

        using var deadline = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(3));
        NamedPipeClientStream pipe;
        try
        {
            pipe = new NamedPipeClientStream(
                ".", pipeName ?? Name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        }
        catch
        {
            return Delivery.NoWindow;
        }

        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                // Short on its own: a window that is there accepts at once, and one that is not should cost the
                // command a blink, not the whole deadline.
                await pipe.ConnectAsync(TimeSpan.FromMilliseconds(500), deadline.Token).ConfigureAwait(false);
            }
            catch
            {
                return Delivery.NoWindow;
            }

            // Connected: from here on a failure is a window that did not take it, not an absent one.
            try
            {
                var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\n" };
                foreach (var line in lines) await writer.WriteLineAsync(line).ConfigureAwait(false);
                await writer.FlushAsync(deadline.Token).ConfigureAwait(false);

                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                var answer = await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false);
                return answer == Accepted ? Delivery.Accepted : Delivery.NotAccepted;
            }
            catch
            {
                return Delivery.NotAccepted;
            }
        }
    }

    /// <summary>
    /// Pure: the request's lines, terminator included — version 1 for paths alone, version 2 when a connection or
    /// a database is named —
    /// or null when it cannot be sent intact. A path or a name is one line of the request, so one that
    /// contains a line break cannot be; nobody names a script or a connection that way, and refusing beats
    /// opening the wrong file.
    /// </summary>
    internal static IReadOnlyList<string>? Encode(ScriptOpenRequest request)
    {
        if (request.Paths.Count == 0) return null;
        string?[] values = [.. request.Paths, request.Connection, request.Database];
        if (values.Any(v => v is not null && (v.Contains('\n') || v.Contains('\r')))) return null;
        // A path is never empty, and an empty one would end the request early. An empty name is how the wire
        // says "none", so a name given as "" cannot be told from no name and is not sent.
        if (request.Paths.Any(string.IsNullOrEmpty) || request.Connection is "" || request.Database is "") return null;

        var lines = new List<string>();
        if (!request.NamesTarget)
        {
            lines.Add(Hello);
        }
        else
        {
            // Version 2 whenever either is named — a database alone included: a version 1 window would open the
            // scripts and drop it, which is the half-open this version exists to prevent.
            lines.Add(HelloWithConnection);
            lines.Add(request.Connection ?? "");
            lines.Add(request.Database ?? "");
        }
        lines.AddRange(request.Paths);
        lines.Add("");
        return lines;
    }

    /// <summary>
    /// Start listening. Each request goes to <paramref name="open"/>, on the listener's own thread —
    /// the caller marshals to wherever it needs to be. Returns null when the pipe cannot be created at all,
    /// which leaves the window working and merely unreachable from the command (§5.2).
    /// </summary>
    public static Listener? Listen(Action<ScriptOpenRequest> open, string? pipeName = null)
    {
        try
        {
            return new Listener(pipeName ?? Name, open);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The window's end: accepts one request at a time until disposed.</summary>
    public sealed class Listener : IAsyncDisposable
    {
        private readonly string _name;
        private readonly Action<ScriptOpenRequest> _open;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        internal Listener(string name, Action<ScriptOpenRequest> open)
        {
            _name = name;
            _open = open;
            // The first server instance is created here, synchronously, so a name that cannot be taken fails
            // Listen rather than a background loop nobody is watching.
            var first = Create();
            _loop = Task.Run(() => LoopAsync(first));
        }

        private NamedPipeServerStream Create() => new(
            _name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        private async Task LoopAsync(NamedPipeServerStream? pipe)
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    pipe ??= Create();
                    await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                    await ServeAsync(pipe).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // One bad client — a dropped connection, a malformed request — must not end the
                    // listening. Back off a little so a pipe that fails on creation cannot spin.
                    try { await Task.Delay(200, _stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
                finally
                {
                    if (pipe is not null) await pipe.DisposeAsync().ConfigureAwait(false);
                    pipe = null;
                }
            }
        }

        private async Task ServeAsync(NamedPipeServerStream pipe)
        {
            // A client that connects and then says nothing must not hold the only listener forever.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));

            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            var hello = await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false);
            if (hello is not (Hello or HelloWithConnection)) return;   // a newer version: take nothing of it

            string? connection = null, database = null;
            if (hello == HelloWithConnection)
            {
                connection = await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false);
                database = await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false);
                if (connection is null || database is null) return;
                if (connection.Length == 0) connection = null;
                if (database.Length == 0) database = null;
            }

            var paths = new List<string>();
            while (await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false) is { Length: > 0 } line)
                paths.Add(line);
            if (paths.Count == 0) return;

            _open(new ScriptOpenRequest(paths, connection, database));

            var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\n" };
            await writer.WriteLineAsync(Accepted).ConfigureAwait(false);
            await writer.FlushAsync(deadline.Token).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            try { await _loop.ConfigureAwait(false); }
            catch { /* stopping; nothing left to report to */ }
            _stop.Dispose();
        }
    }
}
