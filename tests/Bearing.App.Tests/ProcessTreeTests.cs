using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Bearing.Sessions;
using Xunit;

namespace Bearing.App.Tests;

/// <summary>
/// SC8: ending a process tree ends a grandchild — by <see cref="ProcessTree.Kill"/>, by
/// <see cref="ProcessTree.KillAll"/> (what the process-exit hook runs), and when the root has already died.
/// <para>
/// The trees are real child shells: a shell that starts a shell that starts a long wait, all three writing to
/// one inherited stdout pipe. The pipe reaches its end only when every process holding it has gone, so "the
/// read ended" is "the grandchild is gone" on every OS, with no process id to look up.
/// </para>
/// <para>
/// <see cref="ProcessTree.KillAll"/> ends every registered tree in the process, so any test class that starts
/// real trees must be in <see cref="Collection"/> — otherwise it would lose its children mid-test.
/// </para>
/// </summary>
[Collection(Collection)]
public class ProcessTreeTests
{
    /// <summary>The xunit collection for tests that start real child processes through
    /// <see cref="ProcessTree"/>: they never run in parallel with each other.</summary>
    public const string Collection = "Child process trees";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    // A shell → a shell → a 60 s wait that prints "127.0.0.1" once it runs.
    private static readonly ChildScript ThreeDeep = new(
        """cmd /d /s /c "ping -n 60 127.0.0.1" """,
        """sh -c 'echo 127.0.0.1; sleep 60; true'; true""");

    [Fact]
    public async Task A_grandchild_is_gone_after_Kill()
    {
        using var root = await StartThreeDeepAsync();
        var tree = ProcessTree.Attach(root);
        try
        {
            var ended = root.StandardOutput.ReadToEndAsync();
            Assert.False(await Completes(ended, TimeSpan.FromMilliseconds(500)), "the tree should still be running");

            tree.Kill();
            tree.Kill();

            Assert.True(await Completes(ended, Bound), "a process of the tree outlived Kill()");
            await root.WaitForExitAsync().WaitAsync(Bound);
        }
        finally
        {
            tree.Kill();
        }
    }

    [Fact]
    public async Task A_grandchild_is_gone_after_KillAll()
    {
        using var root = await StartThreeDeepAsync();
        var tree = ProcessTree.Attach(root);
        try
        {
            var ended = root.StandardOutput.ReadToEndAsync();

            ProcessTree.KillAll();

            Assert.True(await Completes(ended, Bound), "a process of the tree outlived KillAll()");
            await root.WaitForExitAsync().WaitAsync(Bound);
        }
        finally
        {
            tree.Kill();
        }
    }

    /// <summary>macOS / Linux: once the root has died its children belong to init, and only the process ids
    /// recorded by <see cref="ProcessTree.Snapshot"/> still find them.</summary>
    [SkippableFact]
    public async Task The_recorded_descendants_are_ended_when_the_root_died_first()
    {
        Skip.If(OperatingSystem.IsWindows(), "The recorded-process-id path is the macOS / Linux one; Windows holds the tree in a job.");

        await RootDiesFirstAsync(expectJob: false);
    }

    /// <summary>Windows: the job object holds the descendants, whatever became of the root.</summary>
    [SkippableFact]
    public async Task The_job_ends_the_descendants_when_the_root_died_first()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The job object is the Windows path.");

        await RootDiesFirstAsync(expectJob: true);
    }

    [Fact]
    public void The_process_table_is_read_as_id_and_parent()
    {
        var parents = ProcessTree.ParseProcessTable("    1     0\n  412     1\n 9001   412\nnot a line\n 77\n\n 9002  9001 extra\n");

        Assert.Equal(3, parents.Count);
        Assert.Equal(0, parents[1]);
        Assert.Equal(1, parents[412]);
        Assert.Equal(412, parents[9001]);
    }

    [Fact]
    public void Descendants_are_everything_under_the_root_and_nothing_beside_it()
    {
        var parents = new Dictionary<int, int>
        {
            [1] = 0,
            [100] = 1,     // the root
            [200] = 100,   // child
            [300] = 200,   // grandchild
            [301] = 200,
            [400] = 1,     // a sibling of the root
            [500] = 400,
        };

        Assert.Equal([200, 300, 301], ProcessTree.Descendants(100, parents));
        Assert.Empty(ProcessTree.Descendants(300, parents));
    }

    [Fact]
    public void A_parent_loop_in_the_table_does_not_hang_the_walk()
    {
        var parents = new Dictionary<int, int> { [10] = 20, [20] = 10 };

        Assert.Equal([20], ProcessTree.Descendants(10, parents));
    }

    private static async Task RootDiesFirstAsync(bool expectJob)
    {
        using var root = await StartThreeDeepAsync();
        var tree = ProcessTree.Attach(root);
        try
        {
            Assert.Equal(expectJob, tree.KillsOnCrash);
            tree.Snapshot();
            var ended = root.StandardOutput.ReadToEndAsync();

            // The root alone: its child and grandchild are left running, holding the pipe.
            root.Kill();
            await root.WaitForExitAsync().WaitAsync(Bound);
            Assert.False(await Completes(ended, TimeSpan.FromSeconds(1)), "the descendants should have survived the root");

            tree.Kill();

            Assert.True(await Completes(ended, Bound), "a descendant outlived Kill() after the root had died");
        }
        finally
        {
            tree.Kill();
        }
    }

    /// <summary>Starts the three-deep tree and returns once the grandchild has printed, so the whole chain
    /// exists before anything is killed.</summary>
    private static async Task<Process> StartThreeDeepAsync()
    {
        var root = Process.Start(ChildShell.StartInfo(ThreeDeep))!;
        try
        {
            while (true)
            {
                var line = await root.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
                Assert.True(line is not null, "the child shell ended before its grandchild printed");
                if (line.Contains("127.0.0.1", StringComparison.Ordinal))
                {
                    return root;
                }
            }
        }
        catch
        {
            try { root.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* gone already */ }
            root.Dispose();
            throw;
        }
    }

    private static async Task<bool> Completes(Task task, TimeSpan within)
        => await Task.WhenAny(task, Task.Delay(within)) == task;
}

/// <summary>A child shell's command line, said twice: for cmd.exe and for /bin/sh.</summary>
internal sealed record ChildScript(string Windows, string Unix)
{
    /// <summary>Print <paramref name="line"/> on stdout. The line must hold none of <c>&amp; | &lt; &gt; ^ % '</c>.</summary>
    public static ChildScript Out(string line) => new($"echo {line}", $"echo '{line}'");

    /// <summary>Print <paramref name="line"/> on stderr; an empty one prints a blank line.</summary>
    public static ChildScript Err(string line)
        => new(line.Length == 0 ? ">&2 echo." : $">&2 echo {line}", $"echo '{line}' >&2");

    /// <summary>Do nothing, silently, for about <paramref name="seconds"/>.</summary>
    public static ChildScript Wait(int seconds) => new($"ping -n {seconds + 1} 127.0.0.1 >nul", $"sleep {seconds}");

    public static ChildScript Exit(int code) => new($"exit /b {code}", $"exit {code}");

    public ChildScript Then(ChildScript next) => new($"{Windows}& {next.Windows}", $"{Unix}; {next.Unix}");
}

/// <summary>The one way these tests start a real child: <c>cmd /c</c> on Windows, <c>/bin/sh -c</c>
/// elsewhere. Harmless commands only (echo, ping to loopback, sleep).</summary>
internal static class ChildShell
{
    public static ProcessStartInfo StartInfo(ChildScript script, string? workingDirectory = null)
    {
        ProcessStartInfo startInfo;
        if (OperatingSystem.IsWindows())
        {
            // /s: the outer quotes are stripped and the line runs as written, inner quotes included.
            startInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe")
            {
                Arguments = $"/d /s /c \"{script.Windows.Trim()}\"",
            };
        }
        else
        {
            startInfo = new ProcessStartInfo("/bin/sh");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(script.Unix);
        }

        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        if (workingDirectory is not null)
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        return startInfo;
    }

    /// <summary>A program that does not exist: starting it fails the way a missing <c>aws</c> does.</summary>
    public static ProcessStartInfo Missing()
        => new(Path.Combine(Path.GetTempPath(), "bearing-no-such-cli-" + Guid.NewGuid().ToString("N")));
}
