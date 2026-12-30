using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Bearing.Sessions;

/// <summary>
/// A process and everything it started, ended together. <c>aws ssm start-session</c> runs the Session Manager
/// plugin as its own child, and the plugin is what holds the session and the local port — killing <c>aws</c>
/// alone would leave it running.
/// <para>
/// <b>Windows:</b> the root is put in a job object with kill-on-close. <see cref="Kill"/> terminates the job;
/// and because the job dies with its last handle, a crash or a hard kill of Bearing ends the tree too
/// (<see cref="KillsOnCrash"/>). The job is assigned after the process has started, so a child it spawned
/// before that would be outside it — <see cref="Kill"/> therefore also kills by process id.
/// </para>
/// <para>
/// <b>macOS / Linux:</b> <see cref="Process.Kill(bool)"/> from the root, plus the descendants recorded by
/// <see cref="Snapshot"/>: once the root has died its children belong to init and can no longer be found from
/// it. Each recorded process is checked against its start time before it is signalled, so a process id the
/// system has handed to something else is left alone. Nothing here survives a crash or <c>SIGKILL</c> of
/// Bearing itself: the session then runs until Session Manager's own timeout.
/// </para>
/// <para>
/// Every live tree is registered, and one <see cref="AppDomain.ProcessExit"/> handler kills them all
/// (<see cref="KillAll"/>): quit is fire-and-forget in the app, so without it a normal exit would leave
/// sessions running.
/// </para>
/// </summary>
internal sealed class ProcessTree : IDisposable
{
    private static readonly object Gate = new();
    private static readonly HashSet<ProcessTree> Live = [];

    /// <summary>The runtime derives a process's start time from the machine's boot time, which it may work out
    /// afresh on each read; two readings of one process can differ by a fraction of a second. A process id
    /// reused inside this margin would need the system to run through all its ids in that time.</summary>
    private static readonly TimeSpan StartTimeMargin = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan ProcessListTimeout = TimeSpan.FromSeconds(5);

    private readonly Process _root;
    private readonly List<(int Id, DateTime StartedUtc)> _descendants = [];
    private nint _job;
    private int _killed;

    // Wired once, when the first tree is attached.
    static ProcessTree() => AppDomain.CurrentDomain.ProcessExit += (_, _) => KillAll();

    private ProcessTree(Process root)
    {
        _root = root;
        if (OperatingSystem.IsWindows())
        {
            _job = Job.TryHold(root);
        }
    }

    /// <summary>
    /// Whether the tree also ends when Bearing dies without running <see cref="Kill"/> (a crash, a hard kill):
    /// true only on Windows, and only when the job object could be created and the root assigned to it. False
    /// is not a failure of the session — <see cref="Kill"/> and <see cref="KillAll"/> still end the tree by
    /// process id — it says which guarantee is missing, so nothing has to claim one that was not set up.
    /// </summary>
    public bool KillsOnCrash => Volatile.Read(ref _job) != 0;

    /// <summary>Take <paramref name="root"/> — just started — into a tree and register it. The tree does not
    /// own the <see cref="Process"/> object and never disposes it.</summary>
    public static ProcessTree Attach(Process root)
    {
        var tree = new ProcessTree(root);
        lock (Gate)
        {
            Live.Add(tree);
        }

        return tree;
    }

    /// <summary>
    /// macOS / Linux: record the root's descendants as they are now, each with its start time, so
    /// <see cref="Kill"/> can still end them after the root has gone. Adds to what an earlier call recorded.
    /// Nothing to do on Windows (the job holds them), and nothing once the tree has been killed. Never throws:
    /// a process list that cannot be read records nothing, and the kill from the root still runs.
    /// </summary>
    public void Snapshot()
    {
        if (OperatingSystem.IsWindows() || Volatile.Read(ref _killed) != 0)
        {
            return;
        }

        int rootId;
        try
        {
            rootId = _root.Id;
        }
        catch (InvalidOperationException)
        {
            return;
        }

        foreach (var id in Descendants(rootId, ParseProcessTable(ReadProcessTable())))
        {
            if (StartOf(id) is not { } startedUtc)
            {
                continue;
            }
            lock (_descendants)
            {
                if (!_descendants.Contains((id, startedUtc)))
                {
                    _descendants.Add((id, startedUtc));
                }
            }
        }
    }

    /// <summary>End the root and everything it started, before returning. Idempotent, never throws, and takes
    /// the tree out of the registry.</summary>
    public void Kill()
    {
        if (Interlocked.Exchange(ref _killed, 1) != 0)
        {
            return;
        }
        lock (Gate)
        {
            Live.Remove(this);
        }

        if (OperatingSystem.IsWindows())
        {
            var job = Interlocked.Exchange(ref _job, 0);
            if (job != 0)
            {
                Job.TerminateAndClose(job);
            }
        }

        // By process id as well: on Windows for a child that escaped the job, elsewhere it is the main route.
        // An exited root, or one the OS will not let us signal, is nothing to report from a kill.
        try { _root.Kill(entireProcessTree: true); } catch { /* best-effort */ }
        KillRecorded();
    }

    /// <summary>Kill every registered tree. Runs on process exit; callable so a test can show it.</summary>
    public static void KillAll()
    {
        ProcessTree[] trees;
        lock (Gate)
        {
            trees = [.. Live];
        }

        foreach (var tree in trees)
        {
            tree.Kill();
        }
    }

    public void Dispose() => Kill();

    /// <summary><c>ps -A -o pid=,ppid=</c> read into process id → parent id. Lines that are not two numbers
    /// are skipped. Pure.</summary>
    internal static IReadOnlyDictionary<int, int> ParseProcessTable(string text)
    {
        var parents = new Dictionary<int, int>();
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2
                && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parent))
            {
                parents[id] = parent;
            }
        }

        return parents;
    }

    /// <summary>Every process under <paramref name="root"/> in <paramref name="parents"/> (process id → parent
    /// id), nearest first, the root itself left out. Pure.</summary>
    internal static IReadOnlyList<int> Descendants(int root, IReadOnlyDictionary<int, int> parents)
    {
        var found = new List<int>();
        var seen = new HashSet<int> { root };
        var pending = new Queue<int>();
        pending.Enqueue(root);
        while (pending.Count > 0)
        {
            var parent = pending.Dequeue();
            foreach (var (id, itsParent) in parents)
            {
                if (itsParent == parent && seen.Add(id))
                {
                    found.Add(id);
                    pending.Enqueue(id);
                }
            }
        }

        return found;
    }

    private void KillRecorded()
    {
        (int Id, DateTime StartedUtc)[] recorded;
        lock (_descendants)
        {
            recorded = [.. _descendants];
        }

        foreach (var (id, startedUtc) in recorded)
        {
            try
            {
                using var process = Process.GetProcessById(id);
                // The same id with another start time is another process: never signalled.
                if ((process.StartTime.ToUniversalTime() - startedUtc).Duration() <= StartTimeMargin)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // best-effort: gone already (the kill from the root reached it), or not ours to signal
            }
        }
    }

    private static DateTime? StartOf(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);

            return process.StartTime.ToUniversalTime();
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException
                                      or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // It ended between the listing and this read: nothing to record.
            return null;
        }
    }

    /// <summary>The system's process list as <c>ps</c> prints it; empty when it cannot be read. .NET has no
    /// portable way to ask for a process's parent, and <c>ps</c> is on every macOS and Linux desktop.</summary>
    private static string ReadProcessTable()
    {
        try
        {
            var startInfo = new ProcessStartInfo(File.Exists("/bin/ps") ? "/bin/ps" : "ps")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("-A");
            startInfo.ArgumentList.Add("-o");
            startInfo.ArgumentList.Add("pid=,ppid=");

            using var ps = Process.Start(startInfo);
            if (ps is null)
            {
                return "";
            }

            var output = ps.StandardOutput.ReadToEndAsync();
            if (!output.Wait(ProcessListTimeout))
            {
                try { ps.Kill(); } catch { /* best-effort */ }

                return "";
            }

            return output.Result;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException
                                      or IOException or AggregateException)
        {
            return "";
        }
    }

    /// <summary>The Windows job object. The first native code in Sessions: five kernel32 calls, kept together
    /// and reached only behind <see cref="OperatingSystem.IsWindows()"/>.</summary>
    [SupportedOSPlatform("windows")]
    private static class Job
    {
        private const int ExtendedLimitInformationClass = 9;
        private const uint KillOnJobClose = 0x2000;

        /// <summary>A job with kill-on-close holding <paramref name="root"/>, or 0 when the job could not be
        /// made or the process could not be put in it (it has exited already, or the OS refused). Never throws:
        /// the caller falls back to killing by process id and reports the missing guarantee through
        /// <see cref="KillsOnCrash"/>.</summary>
        public static nint TryHold(Process root)
        {
            var job = CreateJobObjectW(0, null);
            if (job == 0)
            {
                return 0;
            }

            try
            {
                var info = new ExtendedLimitInformation();
                info.BasicLimitInformation.LimitFlags = KillOnJobClose;
                if (SetInformationJobObject(job, ExtendedLimitInformationClass, ref info, (uint)Marshal.SizeOf<ExtendedLimitInformation>())
                    && AssignProcessToJobObject(job, root.Handle))
                {
                    return job;
                }
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception
                                          or NotSupportedException)
            {
                // The process handle could not be had: it exited before it could be held.
            }

            // Nothing is in the job, so closing it kills nothing.
            CloseHandle(job);

            return 0;
        }

        public static void TerminateAndClose(nint job)
        {
            TerminateJobObject(job, 1);
            CloseHandle(job);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimitInformation
        {
            public BasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint CreateJobObjectW(nint attributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(nint job, int informationClass, ref ExtendedLimitInformation information, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(nint job, nint process);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateJobObject(nint job, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(nint handle);
    }
}
