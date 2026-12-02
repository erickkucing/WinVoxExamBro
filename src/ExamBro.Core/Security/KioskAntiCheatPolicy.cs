namespace ExamBro.Core.Security;

/// <summary>
/// Pure-logic kiosk anti-cheat policy helpers shared across Windows services and unit tests.
/// Distinguishes active user-facing offending apps from headless Windows idle-maintenance background tasks,
/// suppresses screensaver/monitor-power syscommands, and rate-limits process notifications per PID.
/// </summary>
public static class KioskAntiCheatPolicy
{
    private const int SysCommandMask = 0xFFF0;
    private const int ScKeyMenu = 0xF100;
    private const int ScScreenSave = 0xF140;
    private const int ScMonitorPower = 0xF170;

    private static readonly HashSet<string> HeadlessCheatTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "autohotkey",
        "cheatengine",
        "obs64",
        "obs32",
        "wireshark",
        "sandboxie",
        "displayswitch"
    };

    /// <summary>
    /// Trims whitespace and removes a trailing <c>.exe</c> suffix for consistent blacklist matching.
    /// </summary>
    public static string NormalizeProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        string trimmed = name.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        return trimmed;
    }

    /// <summary>
    /// Returns true when a blacklisted process must own a visible interactive top-level window
    /// before being flagged, preventing false positives from idle-maintenance background tasks
    /// (such as Edge Startup Boost, Teams updaters, or cloaked UWP hosts).
    /// </summary>
    public static bool RequiresVisibleWindowForOffense(string? normalizedProcessName)
    {
        string normalized = NormalizeProcessName(normalizedProcessName);
        if (string.IsNullOrEmpty(normalized))
        {
            return true;
        }

        return !HeadlessCheatTools.Contains(normalized);
    }

    /// <summary>
    /// Evaluates whether a running process qualifies as an active offending process.
    /// </summary>
    public static bool ShouldTreatProcessAsOffending(
        bool isBlacklisted,
        int currentSessionId,
        int processSessionId,
        bool isCurrentOrDescendantProcess,
        string? normalizedProcessName,
        bool hasVisibleInteractiveWindow)
    {
        if (!isBlacklisted || isCurrentOrDescendantProcess)
        {
            return false;
        }

        if (currentSessionId >= 0 && processSessionId != currentSessionId)
        {
            return false;
        }

        if (RequiresVisibleWindowForOffense(normalizedProcessName) && !hasVisibleInteractiveWindow)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Returns true when a <c>WM_SYSCOMMAND</c> <c>wParam</c> activates menu shortcuts,
    /// the Windows screen saver, or monitor power-off during an active exam session.
    /// </summary>
    public static bool ShouldBlockSysCommand(int wParam)
    {
        int cmd = wParam & SysCommandMask;
        return cmd is ScKeyMenu or ScScreenSave or ScMonitorPower;
    }

    /// <summary>
    /// Deduplicates repeated notifications for the same PID within <paramref name="cooldownMs"/>.
    /// </summary>
    public static bool ShouldEmitProcessNotification(
        IDictionary<int, long> lastNotifiedByPid,
        int pid,
        long nowMs,
        long cooldownMs = 10_000)
    {
        ArgumentNullException.ThrowIfNull(lastNotifiedByPid);

        if (lastNotifiedByPid.TryGetValue(pid, out long lastMs) &&
            nowMs >= lastMs &&
            (nowMs - lastMs) < cooldownMs)
        {
            return false;
        }

        lastNotifiedByPid[pid] = nowMs;
        return true;
    }

    /// <summary>
    /// Removes notification timestamps for process IDs that are no longer running.
    /// </summary>
    public static void PruneExitedPids(
        IDictionary<int, long> lastNotifiedByPid,
        IReadOnlySet<int> livePids)
    {
        ArgumentNullException.ThrowIfNull(lastNotifiedByPid);
        ArgumentNullException.ThrowIfNull(livePids);

        if (lastNotifiedByPid.Count == 0)
        {
            return;
        }

        List<int>? stale = null;
        foreach (int pid in lastNotifiedByPid.Keys)
        {
            if (!livePids.Contains(pid))
            {
                stale ??= new List<int>();
                stale.Add(pid);
            }
        }

        if (stale == null)
        {
            return;
        }

        foreach (int pid in stale)
        {
            lastNotifiedByPid.Remove(pid);
        }
    }
}
