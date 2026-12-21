using System.ComponentModel;
using System.Diagnostics;

namespace Bearing.Sessions;

/// <summary>
/// Runs a command-line tool to its end: no window, both output streams read, a timeout told apart from the
/// caller's cancel, and the process killed on either. One copy of those rules for the Azure CLI
/// (<see cref="AzCli"/>) and the AWS CLI (<see cref="AwsCli"/>), so the two cannot drift.
/// <para>
/// It words nothing: a tool that cannot be started and one that outlives its timeout are typed
/// (<see cref="CliStartException"/>, <see cref="CliTimeoutException"/>) and each caller says them in its own
/// sentence. A non-zero exit is returned, not thrown.
/// </para>
/// </summary>
internal static class CliProcess
{
    /// <summary>How long the line readers get to finish once the process has exited. A process the tool started
    /// and left running (the browser <c>aws sso login</c> opens) can hold the pipes open for as long as it
    /// lives, so the end of the streams is not waited for without a bound.</summary>
    private static readonly TimeSpan DrainAfterExit = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Start <paramref name="startInfo"/> with no window and no shell, stdout and stderr redirected. A caller
    /// that asked for stdin to be redirected gets it closed at once: the tool reads end-of-input rather than
    /// waiting on a prompt nobody can answer. Throws <see cref="CliStartException"/> when it cannot be started.
    /// </summary>
    public static Process Start(ProcessStartInfo startInfo)
    {
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new CliStartException(null);
        }
        catch (Win32Exception ex)
        {
            throw new CliStartException(ex);
        }

        if (startInfo.RedirectStandardInput)
        {
            try { process.StandardInput.Close(); } catch (IOException) { /* it has exited already */ }
        }

        return process;
    }

    /// <summary>
    /// Run <paramref name="startInfo"/> to its end and return its exit code and both streams.
    /// <para>
    /// With <paramref name="line"/> set, the streams are handed over line by line as they arrive instead (never
    /// two lines at once, none after this returns) and <c>Out</c> / <c>Err</c> come back empty.
    /// </para>
    /// <para>
    /// The caller's cancel throws <see cref="OperationCanceledException"/>; outliving
    /// <paramref name="timeout"/> throws <see cref="CliTimeoutException"/>. Either way the process is killed
    /// first — with everything it started, unless <paramref name="killTree"/> is false (a tool whose child must
    /// outlive it).
    /// </para>
    /// </summary>
    public static async Task<(int Exit, string Out, string Err)> RunAsync(
        ProcessStartInfo startInfo, TimeSpan timeout, CancellationToken ct,
        Action<string>? line = null, bool killTree = true)
    {
        using var process = Start(startInfo);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        // The stream reads sit inside the try too: a timeout that fires while the tail of a large answer is
        // still being read is the same timeout, and must not surface as a bare cancellation.
        try
        {
            return line is null
                ? await ReadToEndAsync(process, cts.Token)
                : await ForwardLinesAsync(process, line, cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: killTree); } catch { /* best-effort */ }
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            throw new CliTimeoutException();
        }
    }

    /// <summary>Hand every line of <paramref name="reader"/> to <paramref name="line"/> until the stream ends,
    /// the read is cancelled or the process it belongs to is disposed. A read that ends in any of those ways
    /// is the end, not a failure; what <paramref name="line"/> itself throws is not caught and faults the
    /// task.</summary>
    public static async Task PumpAsync(StreamReader reader, Action<string> line, CancellationToken ct)
    {
        while (true)
        {
            string? text;
            try
            {
                text = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // The read ended with the process, not with a line.
                return;
            }

            if (text is null)
            {
                return;
            }

            line(text);
        }
    }

    private static async Task<(int Exit, string Out, string Err)> ReadToEndAsync(Process process, CancellationToken ct)
    {
        var outTask = process.StandardOutput.ReadToEndAsync(ct);
        var errTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        var (stdout, stderr) = (await outTask, await errTask);

        return (process.ExitCode, stdout, stderr);
    }

    private static async Task<(int Exit, string Out, string Err)> ForwardLinesAsync(
        Process process, Action<string> line, CancellationToken ct)
    {
        var gate = new object();
        var open = true;
        using var reading = new CancellationTokenSource();
        var pumps = Task.WhenAll(
            PumpAsync(process.StandardOutput, Forward, reading.Token),
            PumpAsync(process.StandardError, Forward, reading.Token));
        try
        {
            await process.WaitForExitAsync(ct);
            if (await Task.WhenAny(pumps, Task.Delay(DrainAfterExit, CancellationToken.None)) == pumps)
            {
                await pumps;
            }

            return (process.ExitCode, "", "");
        }
        finally
        {
            lock (gate)
            {
                open = false;
            }
            reading.Cancel();
        }

        // Two streams, one receiver: a line at a time, and nothing once the run is over.
        void Forward(string text)
        {
            lock (gate)
            {
                if (open)
                {
                    line(text);
                }
            }
        }
    }
}

/// <summary>The tool could not be started. The inner exception is the OS's refusal (no such file, most often);
/// none when the runtime started nothing and gave no reason.</summary>
internal sealed class CliStartException(Win32Exception? cause)
    : Exception("The command could not be started.", cause);

/// <summary>The tool was still running when its timeout ran out, and was killed.</summary>
internal sealed class CliTimeoutException() : Exception("The command did not finish in time.");
