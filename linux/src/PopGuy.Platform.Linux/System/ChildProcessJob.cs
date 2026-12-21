using System.Diagnostics;
using System.Runtime.InteropServices;
using PopGuy.Linux.Core.SystemServices;

// Not PopGuy.Platform.System: that namespace would hide System for every System.-qualified name under PopGuy.Platform.
namespace PopGuy.Platform.SystemServices;

/// <summary>
/// The processes PopGuy starts (the AI CLIs, script shells), ended with PopGuy: on <see cref="Dispose"/> and on normal
/// process exit they get SIGTERM and, after a short grace, SIGKILL. Linux has no job objects, so unlike the Windows
/// Job Object this does not cover PopGuy being killed (SIGKILL, a crash): a member then keeps running.
/// <para>
/// <see cref="Shared"/> ends a member's whole tree (the descendants found in /proc when it is disposed). With
/// <see cref="Scripts"/> only the member (the script's shell) ends: what a script starts (an app, a browser) stays open,
/// as with the Windows job's silent breakaway.
/// </para>
/// <para>
/// A pid can be reused after its process ends, so <see cref="Assign"/> records the process's start time (/proc stat) next
/// to the pid and a signal goes only to a process whose start time still matches. PopGuy itself and pids up to 1 are
/// never signalled. A process that leads its own process group is signalled as a group.
/// </para>
/// </summary>
public sealed class ChildProcessJob : IDisposable
{
    private const int SigKill = 9;
    private const int SigTerm = 15;
    private const int MaxDepth = 8;
    private const int MaxDescendants = 512;
    private const int MaxScanned = 65536;
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(2);

    private static readonly Lock s_exitLock = new();
    private static readonly List<ChildProcessJob> s_live = [];
    private static bool s_exitHooked;

    private static readonly Lazy<ChildProcessJob> s_shared = new(() => new ChildProcessJob(killTree: true));
    private static readonly Lazy<ChildProcessJob> s_scripts = new(() => new ChildProcessJob(killTree: false));

    /// <summary>One tracked process: its pid and the start time that tells it from a later process with the same pid.</summary>
    private readonly record struct Target(int Pid, ulong StartTime);

    private readonly bool _killTree;
    private readonly Lock _lock = new();
    private readonly List<Target> _members = [];

    /// <summary>The job for the app's lifetime: its members and their descendants end with PopGuy.</summary>
    public static ChildProcessJob Shared => s_shared.Value;

    /// <summary>The job for script actions' shells: the shell ends with PopGuy, what it started stays.</summary>
    public static ChildProcessJob Scripts => s_scripts.Value;

    private ChildProcessJob(bool killTree)
    {
        _killTree = killTree;
        lock (s_exitLock)
        {
            s_live.Add(this);
            if (s_exitHooked) return;
            s_exitHooked = true;
            AppDomain.CurrentDomain.ProcessExit += static (_, _) => EndAll();
        }
    }

    /// <summary>
    /// Tracks a started process. A process that has already exited is ignored. Never throws for a process that cannot be
    /// read (it then is not tracked): the callers' contract is a throw only when the process would outlive PopGuy, and
    /// nothing here can know that.
    /// </summary>
    public void Assign(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            if (process.HasExited) return;
            var pid = process.Id;
            if (!Signalable(pid) || ReadStat(pid) is not { } stat) return;
            lock (_lock) _members.Add(new Target(pid, stat.StartTime));
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // The process ended or is not ours to inspect.
        }
    }

    /// <summary>Ends the tracked processes now (SIGTERM, then SIGKILL after 2 s). Never call it on <see cref="Shared"/> before exit.</summary>
    public void Dispose()
    {
        if (!OperatingSystem.IsLinux()) return;
        lock (s_exitLock) s_live.Remove(this);
        EndMembers([this]);
    }

    private static void EndAll()
    {
        if (!OperatingSystem.IsLinux()) return;
        ChildProcessJob[] jobs;
        lock (s_exitLock)
        {
            jobs = [.. s_live];
            s_live.Clear();
        }
        EndMembers(jobs);
    }

    /// <summary>SIGTERM to every job's targets, one grace period for all, then SIGKILL to those still running.</summary>
    private static void EndMembers(IReadOnlyList<ChildProcessJob> jobs)
    {
        List<(Target Target, bool Group)> targets = [];
        foreach (var job in jobs)
        {
            Target[] members;
            lock (job._lock)
            {
                members = [.. job._members];
                job._members.Clear();
            }
            if (members.Length == 0) continue;
            var children = job._killTree ? ChildrenByParent() : null;
            foreach (var member in members)
            {
                // Pid reuse: only the process that was assigned.
                if (ReadStat(member.Pid) is not { } stat || stat.StartTime != member.StartTime) continue;
                var group = stat.Pgrp == member.Pid && GroupSignalable(member.Pid);
                targets.Add((member, group));
                if (children is not null) targets.AddRange(Descendants(member.Pid, children).Select(t => (t, false)));
            }
        }
        if (targets.Count == 0) return;

        foreach (var (target, group) in targets) Signal(target, group, SigTerm);
        var deadline = Stopwatch.GetTimestamp() + (long)(Grace.TotalSeconds * Stopwatch.Frequency);
        while (targets.Any(t => IsRunning(t.Target)) && Stopwatch.GetTimestamp() < deadline) Thread.Sleep(50);
        foreach (var (target, group) in targets)
        {
            if (IsRunning(target)) Signal(target, group, SigKill);
        }
    }

    /// <summary>Signals the target if it still is that process; a group leader's whole group when <paramref name="group"/>.</summary>
    private static void Signal(Target target, bool group, int signal)
    {
        if (!IsRunning(target)) return;
        try
        {
            Kill(group ? -target.Pid : target.Pid, signal);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // No libc to call: nothing to do.
        }
    }

    private static bool IsRunning(Target target) =>
        ReadStat(target.Pid) is { } stat && stat.StartTime == target.StartTime && stat.State != 'Z';

    /// <summary>Never PopGuy, init or a non-process.</summary>
    private static bool Signalable(int pid) => pid > 1 && pid != Environment.ProcessId;

    /// <summary>A group is signalled only when it is not PopGuy's own.</summary>
    private static bool GroupSignalable(int pgid) => Signalable(pgid) && pgid != GetPgrp();

    private static (int Ppid, int Pgrp, ulong StartTime, char State)? ReadStat(int pid)
    {
        try
        {
            var content = File.ReadAllText($"/proc/{pid}/stat");
            if (ProcStat.Parse(content) is not { } stat) return null;
            var state = content[(content.LastIndexOf(')') + 1)..].TrimStart() is { Length: > 0 } rest ? rest[0] : '?';
            return (stat.Ppid, stat.Pgrp, stat.StartTime, state);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The live processes' pids and start times by parent pid, from /proc (bounded scan).</summary>
    private static Dictionary<int, List<Target>> ChildrenByParent()
    {
        Dictionary<int, List<Target>> map = [];
        try
        {
            var scanned = 0;
            foreach (var path in Directory.EnumerateDirectories("/proc"))
            {
                if (++scanned > MaxScanned) break;
                if (!int.TryParse(Path.GetFileName(path), out var pid) || pid <= 1) continue;
                if (ReadStat(pid) is not { } stat) continue;
                if (!map.TryGetValue(stat.Ppid, out var list)) map[stat.Ppid] = list = [];
                list.Add(new Target(pid, stat.StartTime));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Whatever was read.
        }
        return map;
    }

    /// <summary>The descendants of <paramref name="root"/> (breadth first, at most 8 generations and 512 processes), never PopGuy.</summary>
    private static List<Target> Descendants(int root, Dictionary<int, List<Target>> children)
    {
        List<Target> found = [];
        HashSet<int> seen = [root];
        List<int> level = [root];
        for (var depth = 0; depth < MaxDepth && level.Count > 0 && found.Count < MaxDescendants; depth++)
        {
            List<int> next = [];
            foreach (var parent in level)
            {
                if (!children.TryGetValue(parent, out var list)) continue;
                foreach (var child in list)
                {
                    if (found.Count >= MaxDescendants) return found;
                    if (!Signalable(child.Pid) || !seen.Add(child.Pid)) continue;
                    found.Add(child);
                    next.Add(child.Pid);
                }
            }
            level = next;
        }
        return found;
    }

    [DllImport("libc.so.6", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int signal);

    [DllImport("libc.so.6", EntryPoint = "getpgrp")]
    private static extern int GetPgrp();
}
