using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bearing.Core.Data;
using Bearing.Data.Aws;

namespace Bearing.Sessions;

/// <summary>Why an <c>aws</c> call did not do what it was asked. The first five are known from what the CLI
/// did or said; <see cref="Other"/> is everything else.</summary>
internal enum AwsCliProblemKind
{
    /// <summary><c>aws</c> could not be started.</summary>
    CliNotFound,

    /// <summary>The CLI said the Session Manager plugin is not installed.</summary>
    PluginNotFound,

    /// <summary>The CLI said the config profile could not be found.</summary>
    ProfileNotFound,

    /// <summary>The CLI said a region must be specified.</summary>
    RegionMissing,

    /// <summary>The call, or the session's start, outlived its bound and was killed.</summary>
    TimedOut,

    /// <summary>Anything else: a non-zero exit, or a session that ended before it was ready.</summary>
    Other,
}

/// <summary>
/// A failed <c>aws</c> call. <paramref name="Detail"/>: for <see cref="AwsCliProblemKind.Other"/>, the cause
/// line — already scrubbed (<see cref="AwsErrorText.Scrub"/>) and free of session ids — or null when there is
/// nothing that may be shown. For the other kinds null: their sentences are built from settings alone.
/// </summary>
internal sealed record AwsCliProblem(AwsCliProblemKind Kind, string? Detail = null);

/// <summary>What the bastion lookup found. "None matched" and "the lookup failed" are two answers and stay
/// two (the tags are wrong / the call is).</summary>
internal abstract record BastionLookup
{
    private BastionLookup()
    {
    }

    /// <summary>A running instance carries the tags.</summary>
    internal sealed record Found(string InstanceId) : BastionLookup;

    /// <summary>The call worked (exit 0) and printed no instance id.</summary>
    internal sealed record NoneMatched : BastionLookup;

    /// <summary>The call itself failed.</summary>
    internal sealed record Failed(AwsCliProblem Problem) : BastionLookup;
}

/// <summary>
/// What looking the server up by its <c>Name</c> tag found (<see cref="AwsTunnel.HostIsNameTag"/>). Five
/// answers that stay five: nothing carries the tag, several instances do, the one that does has no address to
/// forward to, and the call itself failed are each said in their own words — and none of them is ever turned
/// into a server picked for the user.
/// </summary>
internal abstract record ServerLookup
{
    private ServerLookup()
    {
    }

    /// <summary>Exactly one running instance carries the tag. <paramref name="Address"/> is its private IPv4
    /// address, in the form the parser wrote it — never text the CLI printed that did not parse as one.</summary>
    internal sealed record Found(string Address) : ServerLookup;

    /// <summary>The call worked (exit 0) and printed no instance.</summary>
    internal sealed record NoneMatched : ServerLookup;

    /// <summary>More than one running instance carries the tag. None is chosen.</summary>
    internal sealed record SeveralMatched(int Count) : ServerLookup;

    /// <summary>One running instance carries the tag, and what the CLI printed for its private address is not
    /// an IPv4 address.</summary>
    internal sealed record NoAddress : ServerLookup;

    /// <summary>The call itself failed.</summary>
    internal sealed record Failed(AwsCliProblem Problem) : ServerLookup;
}

/// <summary>The six things the Session Manager tunnel asks of the <c>aws</c> CLI. An interface so the
/// tunnel's retry, login and sharing rules are tested against a hand-rolled fake (§4.1).</summary>
internal interface IAwsCli
{
    /// <summary><c>aws ec2 describe-instances …</c> (30 s). Several ids → the lowest (ordinal) one.</summary>
    Task<BastionLookup> FindBastionAsync(AwsTunnel tunnel, CancellationToken ct);

    /// <summary><c>aws ec2 describe-instances …</c> (30 s) for the running instances whose <c>Name</c> tag is
    /// <paramref name="nameTag"/>, under the tunnel's profile and region. One instance → its private IPv4
    /// address; several → their count, never one of them.</summary>
    Task<ServerLookup> FindServerAsync(AwsTunnel tunnel, string nameTag, CancellationToken ct);

    /// <summary><c>aws sts get-caller-identity</c> (30 s). null = it worked.</summary>
    Task<AwsCliProblem?> CheckIdentityAsync(AwsTunnel tunnel, CancellationToken ct);

    /// <summary>True when <c>aws configure get sso_session --profile x</c> or <c>… sso_start_url …</c> prints
    /// a value; true as well when the question cannot be answered (CLI missing, timeout). Keeps neither
    /// value.</summary>
    Task<bool> HasSsoSettingsAsync(string profile, CancellationToken ct);

    /// <summary><c>aws sso login --profile x</c>, 5 minutes. true = exit 0. Each output line (scrubbed) goes
    /// to <paramref name="line"/>, one at a time. On cancel or timeout only the <c>aws</c> process is killed —
    /// never its descendants (the browser it opened). Cancel throws <see cref="OperationCanceledException"/>;
    /// a timeout returns false. What <paramref name="line"/> itself throws is not caught.</summary>
    Task<bool> SsoLoginAsync(string profile, Action<string>? line, CancellationToken ct);

    /// <summary>Starts <c>aws ssm start-session</c>. Never throws for a CLI that cannot be started:
    /// <see cref="IAwsSession.Started"/> completes with the problem.</summary>
    IAwsSession StartSession(AwsTunnel tunnel, string instanceId, string host, int port, int localPort);
}

/// <summary>One <c>aws ssm start-session</c> process tree. Disposing it kills the whole tree synchronously,
/// before returning; a second dispose does nothing.</summary>
internal interface IAwsSession : IDisposable
{
    /// <summary>null = ready; otherwise why the session did not start. Never faults and never cancels by
    /// itself.</summary>
    Task<AwsCliProblem?> Started { get; }

    /// <summary>Completes when the process has exited, whoever ended it.</summary>
    Task Exited { get; }
}

/// <summary>
/// The user's installed <c>aws</c> CLI (v2), run as a child process: Bearing bundles nothing and reads no AWS
/// secret — the <c>aws</c> process resolves the profile itself (§1.9c). Arguments are handed over one by one
/// (<see cref="ProcessStartInfo.ArgumentList"/>), never through a shell.
/// <para>
/// <b>What is kept of the CLI's output:</b> the bastion's instance id; for a Host looked up as a Name tag, the
/// server's private IPv4 address (its instance id is only counted); whether an SSO setting was printed (not
/// the setting); and, for a failure, one cause line, scrubbed. Nothing is logged. The session id the plugin
/// prints is never returned: a line that still holds one gives no cause at all
/// (<see cref="CauseLine"/>), and the captured lines are dropped as soon as the start is decided.
/// </para>
/// </summary>
internal sealed class AwsCli : IAwsCli
{
    /// <summary>The plugin prints this on stdout once its local listener is up (measured, plugin 1.2.650.0:
    /// <c>Waiting for connections...</c>).</summary>
    internal const string ReadyMarker = "Waiting for connections";

    private const string SessionDocument = "AWS-StartPortForwardingSessionToRemoteHost";

    /// <summary>Where the AWS CLI's and the plugin's usual installers put them on macOS / Linux. An app started
    /// from Finder, Spotlight or the dock inherits launchd's minimal PATH, which misses Homebrew (#167).</summary>
    private static readonly string[] WellKnownDirs = ["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin"];

    private static readonly string[] SsoSettings = ["sso_session", "sso_start_url"];

    /// <summary>How long the stream readers get to hand over a dead process's last lines — the cause is among
    /// them. A plugin still holding the pipes has been killed by then, so this is rarely waited out.</summary>
    private static readonly TimeSpan LastLinesWindow = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan ProbeInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ProbeConnectTimeout = TimeSpan.FromSeconds(1);

    /// <summary>The lines of a failed start are few; a child that floods its output keeps only its last ones,
    /// which is where the cause is.</summary>
    private const int CapturedLines = 200;

    // The plugin's failure lines lead with "SessionId: <id> : " (measured). The id is never shown.
    private static readonly Regex SessionIdPrefix = new(
        @"^\s*SessionId:\s*\S+\s*:\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Every way the plugin was seen to name its session: "SessionId: <id>", "sessionId <id>.", "session [<id>]".
    private static readonly Regex SessionIdLabel = new(
        @"session\s*id\b|session\s*\[", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex AnnouncedSessionId = new(
        @"session\s*id\s*:?\s*(?<id>[^\s:\]]+)|session\s*\[\s*(?<id>[^\]\s]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex InstanceId = new(@"^i-[0-9a-fA-F]+$", RegexOptions.CultureInvariant);

    private readonly Func<IReadOnlyList<string>, ProcessStartInfo?> _startInfo;
    private readonly TimeSpan _callTimeout;
    private readonly TimeSpan _readyTimeout;
    private readonly TimeSpan _probeFrom;
    private readonly TimeSpan _settle;
    private readonly TimeSpan _loginTimeout;

    /// <summary>Lookup, identity and each SSO question: 30 s.</summary>
    internal static readonly TimeSpan DefaultCallTimeout = TimeSpan.FromSeconds(30);

    /// <summary>A session must be ready within 30 s of starting.</summary>
    internal static readonly TimeSpan DefaultReadyTimeout = TimeSpan.FromSeconds(30);

    /// <summary>From 5 s on, a port that accepts a connection counts as ready even without the marker.</summary>
    internal static readonly TimeSpan DefaultProbeFrom = TimeSpan.FromSeconds(5);

    /// <summary>How long a session must stay up after its ready line before it is ready (user decision
    /// 2026-12-20, measured: a host the bastion cannot resolve ends the session 60 ms after that line).
    /// Zero would hand the driver a port that is about to close.</summary>
    internal static readonly TimeSpan DefaultSettle = TimeSpan.FromMilliseconds(750);

    /// <summary><c>aws sso login</c> gets 5 minutes.</summary>
    internal static readonly TimeSpan DefaultLoginTimeout = TimeSpan.FromMinutes(5);

    /// <summary>The installed CLI, with the spec's bounds: lookup and identity 30 s each, a session ready
    /// within 30 s (port probing from 5 s on, 750 ms of staying up after the ready line), login 5 minutes.</summary>
    public AwsCli()
        : this(null)
    {
    }

    /// <summary>
    /// For tests: <paramref name="startInfo"/> turns an argument list into what is started (null = the CLI was
    /// not found), so ready detection runs on a child shell and never on the real <c>aws</c>; the bounds can be
    /// shortened. A null argument keeps the default.
    /// </summary>
    internal AwsCli(
        Func<IReadOnlyList<string>, ProcessStartInfo?>? startInfo,
        TimeSpan? callTimeout = null,
        TimeSpan? readyTimeout = null,
        TimeSpan? probeFrom = null,
        TimeSpan? settle = null,
        TimeSpan? loginTimeout = null)
    {
        _startInfo = startInfo ?? StartInfo;
        _callTimeout = callTimeout ?? DefaultCallTimeout;
        _readyTimeout = readyTimeout ?? DefaultReadyTimeout;
        _probeFrom = probeFrom ?? DefaultProbeFrom;
        _settle = settle ?? DefaultSettle;
        _loginTimeout = loginTimeout ?? DefaultLoginTimeout;
    }

    /// <summary>The bounds this instance runs with, for tests: (call, ready, probe from, settle, login).</summary>
    internal (TimeSpan Call, TimeSpan Ready, TimeSpan ProbeFrom, TimeSpan Settle, TimeSpan Login) Bounds
        => (_callTimeout, _readyTimeout, _probeFrom, _settle, _loginTimeout);

    public async Task<BastionLookup> FindBastionAsync(AwsTunnel tunnel, CancellationToken ct)
    {
        var run = await RunAsync(LookupArguments(tunnel), _callTimeout, ct).ConfigureAwait(false);
        if (run.NotRun is { } kind)
        {
            return new BastionLookup.Failed(new AwsCliProblem(kind));
        }
        if (run.Exit != 0)
        {
            return new BastionLookup.Failed(Classify([], Lines(run.Err)));
        }

        // Exit 0 with nothing printed is an answer — nothing matched — not a failure (measured).
        return LowestInstanceId(run.Out) is { } id ? new BastionLookup.Found(id) : new BastionLookup.NoneMatched();
    }

    public async Task<ServerLookup> FindServerAsync(AwsTunnel tunnel, string nameTag, CancellationToken ct)
    {
        var run = await RunAsync(ServerLookupArguments(tunnel, nameTag), _callTimeout, ct).ConfigureAwait(false);
        if (run.NotRun is { } kind)
        {
            return new ServerLookup.Failed(new AwsCliProblem(kind));
        }
        if (run.Exit != 0)
        {
            // As for the bastion: a failed call's stdout is never an answer, and never its cause.
            return new ServerLookup.Failed(Classify([], Lines(run.Err)));
        }

        return ReadServerLookup(run.Out);
    }

    public async Task<AwsCliProblem?> CheckIdentityAsync(AwsTunnel tunnel, CancellationToken ct)
    {
        var run = await RunAsync(IdentityArguments(tunnel), _callTimeout, ct).ConfigureAwait(false);
        if (run.NotRun is { } kind)
        {
            return new AwsCliProblem(kind);
        }

        // Its stdout (account, ARN) is not looked at: only whether the call worked, and stderr when it did not.
        return run.Exit == 0 ? null : Classify([], Lines(run.Err));
    }

    public async Task<bool> HasSsoSettingsAsync(string profile, CancellationToken ct)
    {
        foreach (var setting in SsoSettings)
        {
            var run = await RunAsync(SsoSettingArguments(profile, setting), _callTimeout, ct).ConfigureAwait(false);
            // Only whether something was printed is read; the value (a session name, a start URL) goes no further.
            var printed = run.NotRun is null ? PrintsAValue(run.Exit, run.Out, run.Err) : null;
            if (printed != false)
            {
                // A value — or no answer, which counts as one: the login is then tried, as before this question existed.
                return true;
            }
        }

        return false;
    }

    public async Task<bool> SsoLoginAsync(string profile, Action<string>? line, CancellationToken ct)
    {
        // Line by line even with nobody listening: that is the mode that neither kills what aws started nor
        // waits for the browser to let go of the pipes.
        var run = await RunAsync(LoginArguments(profile), _loginTimeout, ct, Forward, killTree: false).ConfigureAwait(false);

        return run.NotRun is null && run.Exit == 0;

        void Forward(string text)
        {
            if (!string.IsNullOrWhiteSpace(text))
            {
                line?.Invoke(AwsErrorText.Scrub(text.Trim()));
            }
        }
    }

    public IAwsSession StartSession(AwsTunnel tunnel, string instanceId, string host, int port, int localPort)
    {
        var startInfo = _startInfo(SessionArguments(tunnel, instanceId, host, port, localPort));
        if (startInfo is null)
        {
            return new NeverStarted(new AwsCliProblem(AwsCliProblemKind.CliNotFound));
        }

        startInfo.RedirectStandardInput = true;
        try
        {
            return new Session(CliProcess.Start(startInfo), localPort, this);
        }
        catch (CliStartException)
        {
            return new NeverStarted(new AwsCliProblem(AwsCliProblemKind.CliNotFound));
        }
    }

    // ---- Arguments (pure) ---------------------------------------------------------------------------------

    /// <summary>The bastion lookup: running instances carrying the <c>Name</c> tag, and the
    /// <c>Environment</c> tag only when one is set; instance ids as text. Pure.</summary>
    internal static IReadOnlyList<string> LookupArguments(AwsTunnel tunnel)
    {
        List<string> arguments = ["ec2", "describe-instances", "--filters", $"Name=tag:Name,Values={tunnel.BastionName.Trim()}"];
        if (AwsTunnel.Optional(tunnel.BastionEnvironment) is { } environment)
        {
            arguments.Add($"Name=tag:Environment,Values={environment}");
        }
        arguments.AddRange([
            "Name=instance-state-name,Values=running",
            "--query", "Reservations[].Instances[].InstanceId",
            "--output", "text",
        ]);

        return WithProfile(arguments, tunnel);
    }

    /// <summary>The server lookup: running instances whose <c>Name</c> tag is <paramref name="nameTag"/>, each as
    /// its instance id and private IP address, as text. The bastion's <c>Environment</c> tag is the bastion's and
    /// is not asked of the server. The tag is one argument, never a shell's to read — but a comma in it would
    /// separate two values in this filter syntax (measured), which is why the connect recipe refuses one. Pure.</summary>
    internal static IReadOnlyList<string> ServerLookupArguments(AwsTunnel tunnel, string nameTag)
        => WithProfile(
            [
                "ec2", "describe-instances", "--filters",
                $"Name=tag:Name,Values={nameTag.Trim()}",
                "Name=instance-state-name,Values=running",
                "--query", "Reservations[].Instances[].[InstanceId,PrivateIpAddress]",
                "--output", "text",
            ],
            tunnel);

    /// <summary><c>sts get-caller-identity</c> under the tunnel's profile (and region, when set). Pure.</summary>
    internal static IReadOnlyList<string> IdentityArguments(AwsTunnel tunnel)
        => WithProfile(["sts", "get-caller-identity"], tunnel);

    /// <summary>The port-forwarding session through <paramref name="instanceId"/> to
    /// <paramref name="host"/>:<paramref name="port"/> as the bastion sees it, listening on
    /// <paramref name="localPort"/>. <c>--parameters</c> is one argument holding JSON. Pure.</summary>
    internal static IReadOnlyList<string> SessionArguments(AwsTunnel tunnel, string instanceId, string host, int port, int localPort)
        => WithProfile(
            [
                "ssm", "start-session",
                "--target", instanceId,
                "--document-name", SessionDocument,
                "--parameters", SessionParameters(host, port, localPort),
            ],
            tunnel);

    /// <summary><c>configure get &lt;key&gt; --profile x</c>: prints the profile's own value for the key, or
    /// nothing. Pure.</summary>
    internal static IReadOnlyList<string> SsoSettingArguments(string profile, string key)
        => ["configure", "get", key, "--profile", profile.Trim()];

    /// <summary><c>sso login --profile x</c>. Pure.</summary>
    internal static IReadOnlyList<string> LoginArguments(string profile)
        => ["sso", "login", "--profile", profile.Trim()];

    // ---- Reading what the CLI said (pure) -----------------------------------------------------------------

    /// <summary>
    /// The one line that says why a call or a session start failed, or null when no line may be shown:
    /// the last stderr line starting <c>aws: [ERROR]:</c>; else the last non-blank stdout line with its
    /// <c>SessionId: &lt;id&gt; :</c> prefix removed (the plugin reports there, and can exit 0 — measured);
    /// else the last non-blank stderr line that is not the plugin's version warning, which every start prints.
    /// The ready line itself is never a cause. <b>A line that still holds a session id gives null</b> — the id
    /// is never shown. The result is scrubbed. Pure.
    /// </summary>
    internal static string? CauseLine(IReadOnlyList<string> stdout, IReadOnlyList<string> stderr)
    {
        var line = LastCliError(stderr) ?? LastPluginLine(stdout) ?? LastOtherLine(stderr);
        if (line is null)
        {
            return null;
        }

        var cause = SessionIdPrefix.Replace(line, "").Trim();
        if (cause.Length == 0 || HoldsSessionId(cause, stdout, stderr))
        {
            return null;
        }

        return AwsErrorText.Scrub(cause);
    }

    /// <summary>
    /// What a failed call's output says went wrong. Three things the CLI words recognisably get their own
    /// kind (their sentences are then built from settings, not from this text); anything else is
    /// <see cref="AwsCliProblemKind.Other"/> with its <see cref="CauseLine"/>. Pure.
    /// </summary>
    internal static AwsCliProblem Classify(IReadOnlyList<string> stdout, IReadOnlyList<string> stderr)
    {
        // Wording: the plugin line is the CLI's own message as shipped in 2.36.37 (not seen printed — the plugin
        // is installed here); the region and profile lines were measured.
        if (Says(stderr, "SessionManagerPlugin is not found"))
        {
            return new AwsCliProblem(AwsCliProblemKind.PluginNotFound);
        }
        if (Says(stderr, "You must specify a region") || Says(stderr, "(NoRegion)"))
        {
            return new AwsCliProblem(AwsCliProblemKind.RegionMissing);
        }
        if (stderr.Where(line => line.Contains("The config profile (", StringComparison.OrdinalIgnoreCase))
                  .Where(line => line.Contains("could not be found", StringComparison.OrdinalIgnoreCase))
                  .Any())
        {
            return new AwsCliProblem(AwsCliProblemKind.ProfileNotFound);
        }

        return new AwsCliProblem(AwsCliProblemKind.Other, CauseLine(stdout, stderr));
    }

    /// <summary>The lowest (ordinal) instance id in the lookup's text output, or null when it holds none.
    /// Only what has an instance id's shape counts, so nothing else the CLI printed can become a
    /// <c>--target</c>. Pure.</summary>
    internal static string? LowestInstanceId(string output)
        => output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(token => InstanceId.IsMatch(token))
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();

    /// <summary>
    /// What the server lookup's text output says: one line per instance, its id and its private IP address
    /// (measured: <c>i-0…&lt;TAB&gt;10.0.0.5</c>, nothing at all when no instance matched). A line counts only when
    /// it starts with something of an instance id's shape. None → <see cref="ServerLookup.NoneMatched"/>; more
    /// than one → <see cref="ServerLookup.SeveralMatched"/> with the count; one → its address when that is a
    /// dotted-quad IPv4 address, else <see cref="ServerLookup.NoAddress"/>. So nothing else the CLI printed can
    /// become the host a session forwards to. Pure.
    /// </summary>
    internal static ServerLookup ReadServerLookup(string output)
    {
        var instances = output.Split('\n')
            .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(tokens => tokens.Length > 0 && InstanceId.IsMatch(tokens[0]))
            .ToList();

        return instances.Count switch
        {
            0 => new ServerLookup.NoneMatched(),
            1 => instances[0].Length > 1 && Ipv4(instances[0][1]) is { } address
                ? new ServerLookup.Found(address)
                : new ServerLookup.NoAddress(),
            _ => new ServerLookup.SeveralMatched(instances.Count),
        };
    }

    /// <summary><paramref name="text"/> as an IPv4 address in its canonical form, or null. Four dotted parts
    /// are required first: <see cref="IPAddress.TryParse(string?, out IPAddress?)"/> alone reads <c>1</c> as
    /// <c>0.0.0.1</c>.</summary>
    private static string? Ipv4(string text)
        => text.Split('.').Length == 4
           && IPAddress.TryParse(text, out var address)
           && address.AddressFamily == AddressFamily.InterNetwork
            ? address.ToString()
            : null;

    /// <summary>What <c>aws configure get</c> answered: true = it printed a value; false = the profile has no
    /// such setting (exit 0 or 1 with nothing on either stream — measured for a profile without the key);
    /// null = no answer (any other exit, or something on stderr). Looks only at whether text is there. Pure.</summary>
    internal static bool? PrintsAValue(int exit, string stdout, string stderr)
    {
        if (exit is not (0 or 1) || (exit == 1 && !string.IsNullOrWhiteSpace(stderr)))
        {
            return null;
        }

        return !string.IsNullOrWhiteSpace(stdout);
    }

    // ---- Finding aws (pure) -------------------------------------------------------------------------------

    /// <summary>
    /// The <c>aws</c> to start, or null when there is none. Windows: <c>aws.exe</c> in a PATH directory, as a
    /// full path — started directly, so neither cmd.exe nor the current directory has a say; an <c>aws.cmd</c>
    /// shim (a pip install of CLI v1) is not supported and reads as not found. macOS / Linux: PATH, then the
    /// installers' usual directories. Pure over <paramref name="exists"/>.
    /// </summary>
    internal static string? Resolve(string? path, Func<string, bool> exists, bool isWindows)
    {
        // Literal separators, not Path.PathSeparator / Path.Combine: those follow the host, not isWindows.
        if (isWindows)
        {
            return (path ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(dir => dir.Trim().Trim('"').TrimEnd('\\', '/'))
                .Where(dir => dir.Length > 0)
                .Select(dir => $@"{dir}\aws.exe")
                .Where(exists)
                .FirstOrDefault();
        }

        return (path ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Concat(WellKnownDirs)
            .Select(dir => $"{dir.TrimEnd('/')}/aws")
            .Where(exists)
            .FirstOrDefault();
    }

    /// <summary>The PATH the child gets on macOS / Linux: the caller's, then the usual directories it lacks —
    /// <c>aws</c> starts <c>session-manager-plugin</c> by name and must be able to find it. Pure.</summary>
    internal static string ChildPath(string? path)
    {
        var dirs = (path ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries).ToList();
        dirs.AddRange(WellKnownDirs.Where(dir => !dirs.Contains(dir)).ToList());

        return string.Join(':', dirs);
    }

    // ---- Private ------------------------------------------------------------------------------------------

    private static ProcessStartInfo? StartInfo(IReadOnlyList<string> arguments)
    {
        var isWindows = OperatingSystem.IsWindows();
        var path = Environment.GetEnvironmentVariable("PATH");
        if (Resolve(path, File.Exists, isWindows) is not { } aws)
        {
            return null;
        }

        var startInfo = new ProcessStartInfo(aws);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
        if (!isWindows)
        {
            startInfo.Environment["PATH"] = ChildPath(path);
        }

        return startInfo;
    }

    /// <summary>Run <c>aws</c> to its end. A CLI that cannot be started and one that outlives
    /// <paramref name="timeout"/> come back as <see cref="CliRun.NotRun"/>, never as an exception; the caller's
    /// cancel is thrown.</summary>
    private async Task<CliRun> RunAsync(
        IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct,
        Action<string>? line = null, bool killTree = true)
    {
        var startInfo = _startInfo(arguments);
        if (startInfo is null)
        {
            return new CliRun(AwsCliProblemKind.CliNotFound, 0, "", "");
        }

        // Closed at once: nothing here can answer a prompt.
        startInfo.RedirectStandardInput = true;
        try
        {
            var (exit, stdout, stderr) = await CliProcess.RunAsync(startInfo, timeout, ct, line, killTree).ConfigureAwait(false);

            return new CliRun(null, exit, stdout, stderr);
        }
        catch (CliStartException)
        {
            return new CliRun(AwsCliProblemKind.CliNotFound, 0, "", "");
        }
        catch (CliTimeoutException)
        {
            return new CliRun(AwsCliProblemKind.TimedOut, 0, "", "");
        }
    }

    private static IReadOnlyList<string> WithProfile(List<string> arguments, AwsTunnel tunnel)
    {
        arguments.AddRange(["--profile", tunnel.Profile.Trim()]);
        // No --region when none is set: the CLI resolves it (the profile's region, AWS_REGION).
        if (AwsTunnel.Optional(tunnel.Region) is { } region)
        {
            arguments.AddRange(["--region", region]);
        }

        return arguments;
    }

    private static string SessionParameters(string host, int port, int localPort)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            WriteOne(json, "host", host);
            WriteOne(json, "portNumber", port.ToString(CultureInfo.InvariantCulture));
            WriteOne(json, "localPortNumber", localPort.ToString(CultureInfo.InvariantCulture));
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());

        // The document takes every parameter as a list of strings.
        static void WriteOne(Utf8JsonWriter json, string name, string value)
        {
            json.WriteStartArray(name);
            json.WriteStringValue(value);
            json.WriteEndArray();
        }
    }

    private static string[] Lines(string text)
        => text.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();

    private static bool Says(IReadOnlyList<string> lines, string text)
        => lines.Where(line => line.Contains(text, StringComparison.OrdinalIgnoreCase)).Any();

    private static string? LastCliError(IReadOnlyList<string> stderr)
        => stderr.Select(line => line.Trim())
            .Where(line => line.StartsWith("aws: [ERROR]:", StringComparison.Ordinal))
            .LastOrDefault();

    private static string? LastPluginLine(IReadOnlyList<string> stdout)
        => stdout.Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .Where(line => !line.Contains(ReadyMarker, StringComparison.Ordinal))
            .LastOrDefault();

    private static string? LastOtherLine(IReadOnlyList<string> stderr)
    {
        var warning = VersionWarningLines(stderr);
        for (var i = stderr.Count - 1; i >= 0; i--)
        {
            if (!warning.Contains(i) && !string.IsNullOrWhiteSpace(stderr[i]))
            {
                return stderr[i].Trim();
            }
        }

        return null;
    }

    /// <summary>
    /// The indexes of the plugin version warning the CLI writes to stderr at every session start (CLI 2.36.37,
    /// as shipped): a blank line, <c>WARNING: An outdated SessionManagerPlugin version detected. …</c>,
    /// <c>For more information, refer:</c>, a documentation URL, a blank line. It says nothing about why a
    /// start failed. Only lines of that shape are taken, so an error printed straight after it is still read.
    /// </summary>
    private static HashSet<int> VersionWarningLines(IReadOnlyList<string> stderr)
    {
        var block = new HashSet<int>();
        for (var i = 0; i < stderr.Count; i++)
        {
            if (!stderr[i].TrimStart().StartsWith("WARNING: An outdated SessionManagerPlugin version detected", StringComparison.Ordinal))
            {
                continue;
            }

            block.Add(i);
            if (i + 1 < stderr.Count && stderr[i + 1].TrimStart().StartsWith("For more information", StringComparison.Ordinal))
            {
                block.Add(i + 1);
                if (i + 2 < stderr.Count && stderr[i + 2].TrimStart().StartsWith("http", StringComparison.Ordinal))
                {
                    block.Add(i + 2);
                }
            }
        }

        return block;
    }

    /// <summary>Whether <paramref name="cause"/> names a session id: by one of the plugin's labels, or by
    /// holding an id any captured line announced under one (so a wording not seen before is caught too).</summary>
    private static bool HoldsSessionId(string cause, IReadOnlyList<string> stdout, IReadOnlyList<string> stderr)
    {
        if (SessionIdLabel.IsMatch(cause))
        {
            return true;
        }

        return stdout.Concat(stderr)
            .SelectMany(line => AnnouncedSessionId.Matches(line))
            .Select(match => match.Groups["id"].Value.TrimEnd('.'))
            // A real id is long; a short capture is a word that followed the label, and would match anywhere.
            .Where(id => id.Length >= 8)
            .Where(id => cause.Contains(id, StringComparison.Ordinal))
            .Any();
    }

    /// <summary>One finished <c>aws</c> run. <see cref="NotRun"/> set = it did not run to an exit of its own
    /// (not started, or killed at its bound) and the rest is empty.</summary>
    private readonly record struct CliRun(AwsCliProblemKind? NotRun, int Exit, string Out, string Err);

    /// <summary>A session whose <c>aws</c> could not be started: nothing runs, nothing to end.</summary>
    private sealed class NeverStarted(AwsCliProblem problem) : IAwsSession
    {
        public Task<AwsCliProblem?> Started { get; } = Task.FromResult<AwsCliProblem?>(problem);

        public Task Exited => Task.CompletedTask;

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// A started <c>aws ssm start-session</c>. Ready (D8) = the plugin's ready line on stdout <b>and</b> the
    /// process still running once the settle window has passed; or, from the probe delay on, the local port
    /// accepting a connection (a plugin that words its output differently). An exit before the line or inside
    /// the window is a failed start whatever the exit code — a host the bastion cannot resolve prints the
    /// ready line, then the cause, and exits 0 (measured).
    /// </summary>
    private sealed class Session : IAwsSession
    {
        private readonly Process _process;
        private readonly ProcessTree _tree;
        private readonly object _gate = new();
        private readonly TaskCompletionSource _readyLine = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Stops the probe and the timers once the start is decided. Never disposed: it holds no timer or
        // handle of its own, and a probe in mid-attempt may still be reading its token.
        private readonly CancellationTokenSource _starting = new();

        // Null once the start is decided: the lines hold the session id, and nothing is kept of them after that.
        private Queue<string>? _stdout = new();
        private Queue<string>? _stderr = new();

        public Session(Process process, int localPort, AwsCli cli)
        {
            _process = process;
            _tree = ProcessTree.Attach(process);
            // Read to the end of the session, not just to the ready line: a pipe nobody reads fills up and
            // stops the plugin.
            var readers = Task.WhenAll(
                CliProcess.PumpAsync(process.StandardOutput, OnStdout, CancellationToken.None),
                CliProcess.PumpAsync(process.StandardError, OnStderr, CancellationToken.None));
            var exit = process.WaitForExitAsync(CancellationToken.None);
            Exited = exit;
            Started = StartAsync(exit, readers, localPort, cli);
            _ = CleanUpAsync(exit, readers);
        }

        public Task<AwsCliProblem?> Started { get; }

        public Task Exited { get; }

        /// <summary>Kills the tree before returning. The process object is released later, once its exit has
        /// been seen (<see cref="CleanUpAsync"/>): disposing it here would leave <see cref="Exited"/> waiting
        /// for an event that can no longer be raised.</summary>
        public void Dispose()
        {
            _tree.Kill();
            _disposed.TrySetResult();
        }

        private async Task<AwsCliProblem?> StartAsync(Task exit, Task readers, int localPort, AwsCli cli)
        {
            try
            {
                var listening = ProbeAsync(localPort, cli._probeFrom, _starting.Token);
                var deadline = Task.Delay(cli._readyTimeout, _starting.Token);
                var first = await Task.WhenAny(exit, _readyLine.Task, listening, deadline).ConfigureAwait(false);
                if (first == deadline)
                {
                    _tree.Kill();

                    return new AwsCliProblem(AwsCliProblemKind.TimedOut);
                }

                // A probe that faulted is not "ready": let it throw into the catch below.
                await first.ConfigureAwait(false);
                if (first == _readyLine.Task && !exit.IsCompleted)
                {
                    // The plugin is up now; should aws die inside the window, this is what still finds it.
                    _tree.Snapshot();
                    await Task.WhenAny(exit, Task.Delay(cli._settle, _starting.Token)).ConfigureAwait(false);
                }
                if (exit.IsCompleted)
                {
                    return await FailedAsync(readers).ConfigureAwait(false);
                }

                _tree.Snapshot();

                return null;
            }
            catch (Exception)
            {
                // Started never faults (the contract its callers rely on). Whatever went wrong in here, the
                // session cannot be vouched for: it is ended, and reported as not started with no cause named.
                _tree.Kill();

                return new AwsCliProblem(AwsCliProblemKind.Other);
            }
            finally
            {
                _starting.Cancel();
                lock (_gate)
                {
                    _stdout = null;
                    _stderr = null;
                }
            }
        }

        private async Task<AwsCliProblem> FailedAsync(Task readers)
        {
            // aws has gone; a plugin it left behind goes too, which also lets the readers reach the end.
            _tree.Kill();
            await Task.WhenAny(readers, Task.Delay(LastLinesWindow)).ConfigureAwait(false);

            string[] stdout;
            string[] stderr;
            lock (_gate)
            {
                stdout = _stdout?.ToArray() ?? [];
                stderr = _stderr?.ToArray() ?? [];
            }

            return Classify(stdout, stderr);
        }

        /// <summary>Release the process object when it is no longer needed: after the exit (so
        /// <see cref="Exited"/> has completed) and after <see cref="Dispose"/> (the kill by process id starts
        /// from it — a plugin whose <c>aws</c> has died is still found that way where no job holds it).</summary>
        private async Task CleanUpAsync(Task exit, Task readers)
        {
            try
            {
                await exit.ConfigureAwait(false);
                await _disposed.Task.ConfigureAwait(false);
                await Task.WhenAny(readers, Task.Delay(LastLinesWindow)).ConfigureAwait(false);
            }
            finally
            {
                _process.Dispose();
            }
        }

        private void OnStdout(string line)
        {
            Keep(line, stdout: true);
            if (line.Contains(ReadyMarker, StringComparison.Ordinal))
            {
                _readyLine.TrySetResult();
            }
        }

        private void OnStderr(string line) => Keep(line, stdout: false);

        private void Keep(string line, bool stdout)
        {
            lock (_gate)
            {
                var lines = stdout ? _stdout : _stderr;
                if (lines is null)
                {
                    return;
                }

                lines.Enqueue(line);
                if (lines.Count > CapturedLines)
                {
                    lines.Dequeue();
                }
            }
        }

        /// <summary>Completes when 127.0.0.1:<paramref name="port"/> accepts a connection, trying from
        /// <paramref name="from"/> on. Cancelled, never completed, when the start is decided another way.</summary>
        private static async Task ProbeAsync(int port, TimeSpan from, CancellationToken ct)
        {
            await Task.Delay(from, ct).ConfigureAwait(false);
            while (!await AcceptsAsync(port, ct).ConfigureAwait(false))
            {
                await Task.Delay(ProbeInterval, ct).ConfigureAwait(false);
            }
        }

        private static async Task<bool> AcceptsAsync(int port, CancellationToken ct)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(ProbeConnectTimeout);
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), attempt.Token).ConfigureAwait(false);

                return true;
            }
            catch (SocketException)
            {
                return false;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return false;
            }
        }
    }
}
