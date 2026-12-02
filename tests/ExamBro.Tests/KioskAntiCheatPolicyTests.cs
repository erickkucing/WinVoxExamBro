using System.Text.RegularExpressions;
using ExamBro.Core.Security;
using Xunit;

namespace ExamBro.Tests;

/// <summary>
/// Unit and source-contract tests ensuring preventive anti-cheat behavior
/// eliminates idle essay SEVERE_UNPIN false positives, right-click violations,
/// and other desktop false positives while enforcing genuine kiosk protections.
/// </summary>
public class KioskAntiCheatPolicyTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "ExamBro.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new DirectoryNotFoundException("ExamBro.sln not found from test directory.");
    }

    [Theory]
    [InlineData("msedge")]
    [InlineData("chrome")]
    [InlineData("firefox")]
    [InlineData("Teams")]
    [InlineData("Zoom")]
    [InlineData("Discord")]
    [InlineData("Skype")]
    [InlineData("ScreenClippingHost")]
    [InlineData("snippingtool")]
    [InlineData("TeamViewer")]
    [InlineData("AnyDesk")]
    [InlineData("rustdesk")]
    [InlineData("cmd")]
    [InlineData("powershell")]
    [InlineData("pwsh")]
    [InlineData("wt")]
    [InlineData("taskmgr")]
    [InlineData("regedit")]
    [InlineData("mmc")]
    [InlineData("procexp")]
    [InlineData("procmon")]
    [InlineData("custombrowser")]
    public void ShouldTreatProcessAsOffending_IgnoresHeadlessBackgroundProcesses(string processName)
    {
        bool offending = KioskAntiCheatPolicy.ShouldTreatProcessAsOffending(
            isBlacklisted: true,
            currentSessionId: 1,
            processSessionId: 1,
            isCurrentOrDescendantProcess: false,
            normalizedProcessName: processName,
            hasVisibleInteractiveWindow: false);

        Assert.False(offending);
    }

    [Theory]
    [InlineData("msedge")]
    [InlineData("chrome")]
    [InlineData("firefox")]
    [InlineData("Teams")]
    [InlineData("Zoom")]
    [InlineData("Discord")]
    [InlineData("Skype")]
    [InlineData("ScreenClippingHost")]
    [InlineData("snippingtool")]
    [InlineData("TeamViewer")]
    [InlineData("AnyDesk")]
    [InlineData("rustdesk")]
    [InlineData("cmd")]
    [InlineData("powershell")]
    [InlineData("taskmgr")]
    [InlineData("custombrowser")]
    public void ShouldTreatProcessAsOffending_FlagsProcessesWithVisibleInteractiveWindow(string processName)
    {
        bool offending = KioskAntiCheatPolicy.ShouldTreatProcessAsOffending(
            isBlacklisted: true,
            currentSessionId: 1,
            processSessionId: 1,
            isCurrentOrDescendantProcess: false,
            normalizedProcessName: processName,
            hasVisibleInteractiveWindow: true);

        Assert.True(offending);
    }

    [Theory]
    [InlineData("AutoHotkey")]
    [InlineData("CheatEngine")]
    [InlineData("obs64")]
    [InlineData("obs32")]
    [InlineData("wireshark")]
    [InlineData("Sandboxie")]
    [InlineData("DisplaySwitch")]
    public void ShouldTreatProcessAsOffending_AlwaysFlagsExplicitHeadlessCheatToolsInSession(string toolName)
    {
        bool offending = KioskAntiCheatPolicy.ShouldTreatProcessAsOffending(
            isBlacklisted: true,
            currentSessionId: 1,
            processSessionId: 1,
            isCurrentOrDescendantProcess: false,
            normalizedProcessName: toolName,
            hasVisibleInteractiveWindow: false);

        Assert.True(offending);
    }

    [Fact]
    public void ShouldTreatProcessAsOffending_RespectsBlacklistDescendantAndSessionFilters()
    {
        Assert.False(KioskAntiCheatPolicy.ShouldTreatProcessAsOffending(
            isBlacklisted: false,
            currentSessionId: 1,
            processSessionId: 1,
            isCurrentOrDescendantProcess: false,
            normalizedProcessName: "CheatEngine",
            hasVisibleInteractiveWindow: true));

        Assert.False(KioskAntiCheatPolicy.ShouldTreatProcessAsOffending(
            isBlacklisted: true,
            currentSessionId: 1,
            processSessionId: 1,
            isCurrentOrDescendantProcess: true,
            normalizedProcessName: "msedge",
            hasVisibleInteractiveWindow: true));

        Assert.False(KioskAntiCheatPolicy.ShouldTreatProcessAsOffending(
            isBlacklisted: true,
            currentSessionId: 1,
            processSessionId: 2,
            isCurrentOrDescendantProcess: false,
            normalizedProcessName: "msedge",
            hasVisibleInteractiveWindow: true));
    }

    [Theory]
    [InlineData(0xF100, true)]  // SC_KEYMENU
    [InlineData(0xF140, true)]  // SC_SCREENSAVE
    [InlineData(0xF142, true)]  // SC_SCREENSAVE with low-nibble flag
    [InlineData(0xF170, true)]  // SC_MONITORPOWER
    [InlineData(0xF171, true)]  // SC_MONITORPOWER low power
    [InlineData(0xF172, true)]  // SC_MONITORPOWER power off
    [InlineData(0xF060, false)] // SC_CLOSE
    [InlineData(0xF120, false)] // SC_RESTORE
    [InlineData(0xF020, false)] // SC_MINIMIZE
    public void ShouldBlockSysCommand_BlocksScreenSaverMonitorPowerAndKeyMenuOnly(int wParam, bool expectedBlock)
    {
        Assert.Equal(expectedBlock, KioskAntiCheatPolicy.ShouldBlockSysCommand(wParam));
    }

    [Fact]
    public void ShouldEmitProcessNotification_DeduplicatesWithinCooldownAndPrunesExitedPids()
    {
        var tracker = new Dictionary<int, long>();

        Assert.True(KioskAntiCheatPolicy.ShouldEmitProcessNotification(tracker, pid: 4040, nowMs: 1_000, cooldownMs: 10_000));
        Assert.False(KioskAntiCheatPolicy.ShouldEmitProcessNotification(tracker, pid: 4040, nowMs: 2_500, cooldownMs: 10_000));
        Assert.False(KioskAntiCheatPolicy.ShouldEmitProcessNotification(tracker, pid: 4040, nowMs: 10_999, cooldownMs: 10_000));
        Assert.True(KioskAntiCheatPolicy.ShouldEmitProcessNotification(tracker, pid: 4040, nowMs: 11_000, cooldownMs: 10_000));

        // Different PID still emits immediately
        Assert.True(KioskAntiCheatPolicy.ShouldEmitProcessNotification(tracker, pid: 5050, nowMs: 11_100, cooldownMs: 10_000));

        // Prune exited PIDs cleanly
        var livePids = new HashSet<int> { 5050 };
        KioskAntiCheatPolicy.PruneExitedPids(tracker, livePids);

        Assert.False(tracker.ContainsKey(4040));
        Assert.True(tracker.ContainsKey(5050));
    }

    [Fact]
    public void ExamWindow_NeverEmitsSevereUnpinOrKeyboardClipboardWebStrikes_AndManagesKeepAwake()
    {
        string path = Path.Combine(FindRepoRoot(), "src", "ExamBro.Exam", "Views", "ExamWindow.xaml.cs");
        Assert.True(File.Exists(path), $"ExamWindow source file not found: {path}");

        string source = File.ReadAllText(path);
        string withoutLineComments = Regex.Replace(source, @"(?m)^\s*//.*$", string.Empty);

        Assert.DoesNotContain("NotifyWebAntiCheatSevereViolation", withoutLineComments, StringComparison.Ordinal);
        Assert.DoesNotContain("clipboard_action", withoutLineComments, StringComparison.Ordinal);
        Assert.DoesNotContain("\"window_blur\"", withoutLineComments, StringComparison.Ordinal);

        Assert.Contains("new DisplayKeepAwakeService(", withoutLineComments, StringComparison.Ordinal);
        Assert.Contains(".Engage()", withoutLineComments, StringComparison.Ordinal);
        Assert.Contains("_keepAwakeService?.Dispose()", withoutLineComments, StringComparison.Ordinal);
        Assert.Contains("KioskAntiCheatPolicy.ShouldBlockSysCommand", withoutLineComments, StringComparison.Ordinal);
    }

    [Fact]
    public void CbtBridge_DisablesContextMenuInCapturePhaseAndSuppressesFalsePositiveViolationTypes()
    {
        string path = Path.Combine(FindRepoRoot(), "src", "ExamBro.Exam", "Resources", "cbt-bridge.js");
        Assert.True(File.Exists(path), $"cbt-bridge.js not found at {path}");

        string content = File.ReadAllText(path);

        Assert.Matches(
            new Regex(@"window\.addEventListener\s*\(\s*['""]contextmenu['""][\s\S]{0,400}?,\s*true\s*\)", RegexOptions.Singleline),
            content);
        Assert.Contains("context_menu", content, StringComparison.Ordinal);
        Assert.Contains("clipboard_action", content, StringComparison.Ordinal);
        Assert.Contains("devtools_open", content, StringComparison.Ordinal);
        Assert.Contains("data-features", content, StringComparison.Ordinal);
        Assert.Contains("visibilityState", content, StringComparison.Ordinal);
        Assert.Contains("isExtended", content, StringComparison.Ordinal);
    }
}
