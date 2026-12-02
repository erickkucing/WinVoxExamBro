using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ExamBro.Core.Models;
using ExamBro.Core.Navigation;
using ExamBro.Core.Security;
using Xunit;

namespace ExamBro.Tests;

/// <summary>
/// Regression tests for Top Bar isolation, reopened finished exam session transitions,
/// password verification consolidation, and vertical cursor symmetry / accessibility across XAML dialogs.
/// </summary>
public class OverlayAndUiInvariantsTests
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

    private static XDocument LoadRepoXml(string relativePath)
    {
        string fullPath = Path.Combine(FindRepoRoot(), relativePath);
        Assert.True(File.Exists(fullPath), $"Expected file not found: {fullPath}");
        return XDocument.Load(fullPath);
    }

    [Fact]
    public void OverlayStateTracker_ReopenedFinishedSession_DismissesCompletionAndSyncsSuppressedBlur()
    {
        var tracker = new ExamOverlayStateTracker();
        const string exitPattern = "*/exam/finished/*";

        // 1. Finish exam navigation completes on exit URL
        tracker.OnNavigationStarting("http://192.168.70.9/exam/finished/abc", exitPattern);
        Assert.False(tracker.CompletionVisible); // Wait for HTTP response/completion (avoids flash on 302 reopen redirect)

        tracker.OnNavigationCompleted("http://192.168.70.9/exam/finished/abc", isSuccess: true, exitPattern);
        Assert.True(tracker.CompletionVisible);
        Assert.True(tracker.IsWebOverlayActive);

        // 2. Proctor reopens session -> reload on /exam/finished/abc returns 302 to /exam/workspace/abc
        tracker.OnNavigationStarting("http://192.168.70.9/exam/finished/abc", exitPattern);
        tracker.OnNavigationStarting("http://192.168.70.9/exam/workspace/abc", exitPattern);
        Assert.False(tracker.CompletionVisible);
        Assert.False(tracker.IsWebOverlayActive);

        tracker.OnNavigationCompleted("http://192.168.70.9/exam/workspace/abc", isSuccess: true, exitPattern);
        Assert.False(tracker.CompletionVisible);
        Assert.False(tracker.IsWebOverlayActive);

        // 3. Even if CBT_FINISHED arrived before reopen, CBT_CONFIG on active workspace closes completion
        tracker.SetCompletionVisible(true);
        Assert.True(tracker.CompletionVisible);
        tracker.OnCbtConfigReceived(isLocked: false);
        Assert.False(tracker.CompletionVisible);
        Assert.False(tracker.IsWebOverlayActive);
    }

    [Fact]
    public void OverlayStateTracker_OverlappingOverlays_NeverClearsWebSuppressionPrematurely()
    {
        var tracker = new ExamOverlayStateTracker();

        tracker.SetLockVisible(true);
        tracker.SetExitDialogOpen(true);
        Assert.True(tracker.IsWebOverlayActive);

        // Cancelling ExitDialog while LockScreen is STILL locked must keep web overlay suppression active
        tracker.SetExitDialogOpen(false);
        Assert.True(tracker.LockVisible);
        Assert.True(tracker.IsWebOverlayActive);

        // Dismissing transient warning while LockScreen is STILL locked must keep suppression active
        tracker.SetWarningVisible(true);
        tracker.SetWarningVisible(false);
        Assert.True(tracker.IsWebOverlayActive);

        // Only after Unlock does suppression clear
        tracker.SetLockVisible(false);
        Assert.False(tracker.IsWebOverlayActive);
    }

    [Fact]
    public void OverlayStateTracker_ResolveReloadTarget_RecoversFromErrorPageBlankUrl()
    {
        string? target1 = ExamOverlayStateTracker.ResolveReloadTarget(
            "about:blank",
            "http://192.168.70.9/exam/workspace/s-1",
            "http://192.168.70.9/login");
        Assert.Equal("http://192.168.70.9/exam/workspace/s-1", target1);

        string? target2 = ExamOverlayStateTracker.ResolveReloadTarget(
            "data:text/html,error",
            string.Empty,
            "http://192.168.70.9/login");
        Assert.Equal("http://192.168.70.9/login", target2);

        string? normal = ExamOverlayStateTracker.ResolveReloadTarget(
            "http://192.168.70.9/exam/workspace/s-1",
            "http://192.168.70.9/exam/workspace/s-1",
            "http://192.168.70.9/login");
        Assert.Null(normal); // Null signals standard webView.Reload()
    }

    [Fact]
    public void OverlayStateTracker_ShouldDisableWebViewInput_KeepsWebViewInteractiveOnFinishedAndWarningScreens()
    {
        var tracker = new ExamOverlayStateTracker();
        const string exitPattern = "*/exam/finished/*";

        Assert.False(tracker.ShouldDisableWebViewInput);

        // Finished page sets CompletionVisible + IsWebOverlayActive, but MUST NOT disable WebView input
        tracker.OnNavigationCompleted("http://192.168.70.9/exam/finished/abc", isSuccess: true, exitPattern);
        tracker.OnCbtFinished();
        tracker.OnWindowCloseRequested();
        Assert.True(tracker.CompletionVisible);
        Assert.True(tracker.IsWebOverlayActive);
        Assert.False(tracker.ShouldDisableWebViewInput);

        // Navigating back to dashboard clears CompletionVisible and keeps WebView interactive
        tracker.OnNavigationStarting("http://192.168.70.9/siswa/dashboard", exitPattern);
        tracker.OnNavigationCompleted("http://192.168.70.9/siswa/dashboard", isSuccess: true, exitPattern);
        Assert.False(tracker.CompletionVisible);
        Assert.False(tracker.IsWebOverlayActive);
        Assert.False(tracker.ShouldDisableWebViewInput);

        // Warning state keeps web dismissal buttons interactive
        tracker.SetWarningVisible(true);
        Assert.True(tracker.IsWebOverlayActive);
        Assert.False(tracker.ShouldDisableWebViewInput);
        tracker.SetWarningVisible(false);
        Assert.False(tracker.ShouldDisableWebViewInput);

        // ExitDialog disables WebView input while open
        tracker.SetExitDialogOpen(true);
        Assert.True(tracker.ShouldDisableWebViewInput);
        tracker.SetExitDialogOpen(false);
        Assert.False(tracker.ShouldDisableWebViewInput);

        // Lockout disables WebView input, including when ExitDialog overlaps and cancels
        tracker.SetLockVisible(true);
        Assert.True(tracker.ShouldDisableWebViewInput);
        tracker.SetExitDialogOpen(true);
        Assert.True(tracker.ShouldDisableWebViewInput);
        tracker.SetExitDialogOpen(false);
        Assert.True(tracker.ShouldDisableWebViewInput);
        tracker.SetLockVisible(false);
        Assert.False(tracker.ShouldDisableWebViewInput);
    }

    [Fact]
    public void PasswordVerifier_HandlesProctorAdminAndUnconfiguredFallbackCorrectly()
    {
        var cfg = ExamConfig.CreateDefault();
        Assert.True(PasswordVerifier.VerifyProctorOrAdmin(cfg, "admin"));
        Assert.False(PasswordVerifier.VerifyProctorOrAdmin(cfg, "wrong"));
        Assert.False(PasswordVerifier.VerifyProctorOrAdmin(cfg, string.Empty));

        var (adminHash, adminSalt) = PasswordHasher.HashPassword("AdminSecret#9");
        var (proctorHash, proctorSalt) = PasswordHasher.HashPassword("ProctorSecret#9");
        cfg.Admin.AdminPasswordHash = adminHash;
        cfg.Admin.AdminPasswordSalt = adminSalt;
        cfg.Admin.ProctorPasswordHash = proctorHash;
        cfg.Admin.ProctorPasswordSalt = proctorSalt;

        Assert.True(PasswordVerifier.VerifyProctorOrAdmin(cfg, "ProctorSecret#9"));
        Assert.True(PasswordVerifier.VerifyProctorOrAdmin(cfg, "AdminSecret#9"));
        Assert.False(PasswordVerifier.VerifyProctorOrAdmin(cfg, "admin"));
    }

    [Fact]
    public void ExamWindowXaml_IsolatesTopBarAboveContentOverlays()
    {
        var doc = LoadRepoXml("src/ExamBro.Exam/Views/ExamWindow.xaml");
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var topToolbar = doc.Descendants()
            .FirstOrDefault(e => e.Attribute(x + "Name")?.Value == "topToolbar");
        Assert.NotNull(topToolbar);

        var contentHost = doc.Descendants()
            .FirstOrDefault(e => e.Attribute(x + "Name")?.Value == "browserContentHost");
        Assert.NotNull(contentHost);

        // Top toolbar and content host must occupy separate Grid rows so no content overlay can darken or block the top bar
        Assert.Equal("0", topToolbar!.Attribute("Grid.Row")?.Value);
        Assert.Equal("1", contentHost!.Attribute("Grid.Row")?.Value);

        string[] overlayNames = { "pnlWebViewInitError", "warningOverlay", "lockScreen", "completionOverlay" };
        foreach (string name in overlayNames)
        {
            var overlay = contentHost.Descendants()
                .FirstOrDefault(e => e.Attribute(x + "Name")?.Value == name);
            Assert.NotNull(overlay);
        }

        // WebView2 must also live inside browserContentHost, not above topToolbar
        Assert.NotNull(contentHost.Descendants().FirstOrDefault(e => e.Attribute(x + "Name")?.Value == "webView"));
    }

    [Theory]
    [InlineData("src/ExamBro.Exam/Views/ExitDialog.xaml", new[] { "pwdExit" })]
    [InlineData("src/ExamBro.Exam/Views/LockScreen.xaml", new[] { "pwdProctor" })]
    [InlineData("src/ExamBro.Config/Views/LoginDialog.xaml", new[] { "TxtPassword" })]
    [InlineData("src/ExamBro.Config/Views/PasswordPromptDialog.xaml", new[] { "TxtPassword", "TxtConfirmPassword" })]
    [InlineData("src/ExamBro.Config/Views/ChangePasswordDialog.xaml", new[] { "TxtCurrentPassword", "TxtNewPassword", "TxtConfirmPassword" })]
    [InlineData("src/ExamBro.Config/Views/SetupWizardDialog.xaml", new[] { "TxtAdminPassword", "TxtAdminPasswordConfirm", "TxtProctorPassword", "TxtProctorPasswordConfirm" })]
    public void PasswordDialogs_CenterCaretVerticallyAndExposeRevealToggles(string relativePath, string[] passwordBoxNames)
    {
        var doc = LoadRepoXml(relativePath);
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        foreach (string pwdName in passwordBoxNames)
        {
            var pwd = doc.Descendants(wpf + "PasswordBox")
                .FirstOrDefault(e => e.Attribute(x + "Name")?.Value == pwdName);
            Assert.NotNull(pwd);
            Assert.Equal("Center", pwd!.Attribute("VerticalContentAlignment")?.Value);

            var parentGrid = pwd.Ancestors(wpf + "Grid").FirstOrDefault();
            Assert.NotNull(parentGrid);

            var pairedTextBox = parentGrid!.Descendants(wpf + "TextBox").FirstOrDefault();
            Assert.NotNull(pairedTextBox);
            Assert.Equal("Center", pairedTextBox!.Attribute("VerticalContentAlignment")?.Value);

            var toggleBtn = parentGrid.Descendants(wpf + "ToggleButton").FirstOrDefault();
            Assert.NotNull(toggleBtn);
        }
    }

    [Fact]
    public void ExitDialogXaml_EnforcesKeyboardCancelAndDefaultAndWaiContrast()
    {
        var doc = LoadRepoXml("src/ExamBro.Exam/Views/ExitDialog.xaml");
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var cancelBtn = doc.Descendants(wpf + "Button")
            .FirstOrDefault(e => e.Attribute(x + "Name")?.Value == "btnCancel");
        var confirmBtn = doc.Descendants(wpf + "Button")
            .FirstOrDefault(e => e.Attribute(x + "Name")?.Value == "btnConfirmExit");

        Assert.NotNull(cancelBtn);
        Assert.NotNull(confirmBtn);
        Assert.Equal("True", cancelBtn!.Attribute("IsCancel")?.Value);
        Assert.Equal("True", confirmBtn!.Attribute("IsDefault")?.Value);
    }

    [Fact]
    public void OverlayFocusTraps_CycleTabNavigationAndKeepToolbarFocusable()
    {
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var examDoc = LoadRepoXml("src/ExamBro.Exam/Views/ExamWindow.xaml");
        foreach (string overlayName in new[] { "pnlWebViewInitError", "warningOverlay", "lockScreen", "completionOverlay" })
        {
            var overlay = examDoc.Descendants()
                .FirstOrDefault(e => e.Attribute(x + "Name")?.Value == overlayName);
            Assert.NotNull(overlay);
            Assert.Equal("Cycle", overlay!.Attribute("KeyboardNavigation.TabNavigation")?.Value);
            Assert.Equal("True", overlay.Attribute("FocusManager.IsFocusScope")?.Value);
        }

        // ToolbarButtonStyle and btnZoomReset must stay keyboard-focusable with ExamFocusVisualStyle
        var toolbarStyle = examDoc.Descendants(wpf + "Style")
            .FirstOrDefault(e => e.Attribute(x + "Key")?.Value == "ToolbarButtonStyle");
        Assert.NotNull(toolbarStyle);

        var focusableSetter = toolbarStyle!.Elements(wpf + "Setter")
            .FirstOrDefault(s => s.Attribute("Property")?.Value == "Focusable");
        Assert.NotNull(focusableSetter);
        Assert.Equal("True", focusableSetter!.Attribute("Value")?.Value);

        var toolbarFocusVisual = toolbarStyle.Elements(wpf + "Setter")
            .FirstOrDefault(s => s.Attribute("Property")?.Value == "FocusVisualStyle");
        Assert.NotNull(toolbarFocusVisual);
        Assert.Contains("ExamFocusVisualStyle", toolbarFocusVisual!.Attribute("Value")?.Value ?? string.Empty);

        var zoomReset = examDoc.Descendants(wpf + "Button")
            .FirstOrDefault(e => e.Attribute(x + "Name")?.Value == "btnZoomReset");
        Assert.NotNull(zoomReset);
        Assert.NotEqual("False", zoomReset!.Attribute("Focusable")?.Value);
        Assert.Contains("ExamFocusVisualStyle", zoomReset.Attribute("FocusVisualStyle")?.Value ?? string.Empty);

        var initErrorExit = examDoc.Descendants(wpf + "Button")
            .FirstOrDefault(e => e.Attribute(x + "Name")?.Value == "btnInitErrorExit");
        Assert.NotNull(initErrorExit);
        Assert.Contains("ExamFocusVisualStyle", initErrorExit!.Attribute("FocusVisualStyle")?.Value ?? string.Empty);

        // UserControl overlays must also cycle Tab navigation, keep FocusScope, and apply ExamFocusVisualStyle
        var overlayChecks = new (string Path, string ButtonName)[]
        {
            ("src/ExamBro.Exam/Views/LockScreen.xaml", "btnUnlock"),
            ("src/ExamBro.Exam/Views/WarningOverlay.xaml", "btnDismiss"),
            ("src/ExamBro.Exam/Views/CompletionOverlay.xaml", "btnExitNow")
        };

        foreach (var (path, buttonName) in overlayChecks)
        {
            var doc = LoadRepoXml(path);
            Assert.Equal("Cycle", doc.Root?.Attribute("KeyboardNavigation.TabNavigation")?.Value);
            Assert.Equal("True", doc.Root?.Attribute("FocusManager.IsFocusScope")?.Value);

            var button = doc.Descendants(wpf + "Button")
                .FirstOrDefault(e => e.Attribute(x + "Name")?.Value == buttonName);
            Assert.NotNull(button);
            Assert.Contains("ExamFocusVisualStyle", button!.Attribute("FocusVisualStyle")?.Value ?? string.Empty);
        }

        // SyncWebOverlayActive must toggle webView.IsEnabled without disabling topToolbar
        string codeBehind = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "ExamBro.Exam", "Views", "ExamWindow.xaml.cs"));
        var syncMethodMatch = Regex.Match(
            codeBehind,
            @"private\s+void\s+SyncWebOverlayActive\s*\(\s*\)\s*\{[\s\S]*?\n\s{4}\}");
        Assert.True(syncMethodMatch.Success, "SyncWebOverlayActive() method not found in ExamWindow.xaml.cs.");
        string syncBodyCode = Regex.Replace(syncMethodMatch.Value, @"(?m)^\s*//.*$", string.Empty);
        Assert.Contains("ShouldDisableWebViewInput", syncBodyCode);
        Assert.Contains("webView.IsEnabled = !disableWebInput;", syncBodyCode);
        Assert.DoesNotContain("webView.IsEnabled = !isOverlayActive;", syncBodyCode);
        Assert.DoesNotContain("topToolbar.IsEnabled", syncBodyCode);
        Assert.DoesNotContain("topToolbar.Visibility", syncBodyCode);
    }

    [Fact]
    public void SetupWizardAndDialogs_EnforceAccessibleNamesLiveRegionsAndContrast()
    {
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var wizardDoc = LoadRepoXml("src/ExamBro.Config/Views/SetupWizardDialog.xaml");

        var startUrlBox = wizardDoc.Descendants(wpf + "TextBox")
            .FirstOrDefault(e => e.Attribute(x + "Name")?.Value == "TxtStartUrl");
        Assert.NotNull(startUrlBox);
        Assert.Equal("Start URL", startUrlBox!.Attribute("AutomationProperties.Name")?.Value);

        var startUrlLabel = wizardDoc.Descendants(wpf + "Label")
            .FirstOrDefault(e => (e.Attribute("Target")?.Value ?? string.Empty).Contains("ElementName=TxtStartUrl"));
        Assert.NotNull(startUrlLabel);

        foreach (string errName in new[] { "TxtAdminError", "TxtProctorError", "TxtUrlError" })
        {
            var errText = wizardDoc.Descendants(wpf + "TextBlock")
                .FirstOrDefault(e => e.Attribute(x + "Name")?.Value == errName);
            Assert.NotNull(errText);
            Assert.Equal("Assertive", errText!.Attribute("AutomationProperties.LiveSetting")?.Value);
        }

        var headerSubtitle = wizardDoc.Descendants(wpf + "TextBlock")
            .FirstOrDefault(e => e.Attribute(x + "Name")?.Value == "TxtHeaderSubtitle");
        Assert.NotNull(headerSubtitle);
        Assert.Equal("#E2E8F0", headerSubtitle!.Attribute("Foreground")?.Value);

        var changePwdDoc = LoadRepoXml("src/ExamBro.Config/Views/ChangePasswordDialog.xaml");
        var strengthBar = changePwdDoc.Descendants(wpf + "ProgressBar")
            .FirstOrDefault(e => e.Attribute(x + "Name")?.Value == "ProgressStrength");
        Assert.NotNull(strengthBar);
        Assert.Equal("Kekuatan password", strengthBar!.Attribute("AutomationProperties.Name")?.Value);

        var strengthLabel = changePwdDoc.Descendants(wpf + "TextBlock")
            .FirstOrDefault(e => e.Attribute(x + "Name")?.Value == "TxtStrengthLabel");
        Assert.NotNull(strengthLabel);
        Assert.Equal("Polite", strengthLabel!.Attribute("AutomationProperties.LiveSetting")?.Value);

        var configAppDoc = LoadRepoXml("src/ExamBro.Config/App.xaml");
        var secondaryBrush = configAppDoc.Descendants(wpf + "SolidColorBrush")
            .FirstOrDefault(e => e.Attribute(x + "Key")?.Value == "SecondaryTextBrush");
        var successBrush = configAppDoc.Descendants(wpf + "SolidColorBrush")
            .FirstOrDefault(e => e.Attribute(x + "Key")?.Value == "SuccessBrush");
        Assert.NotNull(secondaryBrush);
        Assert.NotNull(successBrush);
        Assert.Equal("#595959", secondaryBrush!.Attribute("Color")?.Value);
        Assert.Equal("#1B5E20", successBrush!.Attribute("Color")?.Value);
    }

    [Fact]
    public void PasswordRevealHelper_PreservesKeyboardToggleFocusAndFieldLabels()
    {
        string helperPath = Path.Combine(FindRepoRoot(), "src", "ExamBro.Exam", "Helpers", "PasswordRevealHelper.cs");
        Assert.True(File.Exists(helperPath), $"PasswordRevealHelper not found at {helperPath}");

        string source = File.ReadAllText(helperPath);
        Assert.Contains("PreviewMouseLeftButtonDown", source);
        Assert.Contains("PreviewTouchDown", source);
        Assert.Contains("_toggleButton.IsKeyboardFocused", source);
        Assert.Contains("string? fieldLabel = null", source);
        Assert.Contains("AutomationProperties.GetName(_passwordBox)", source);
        Assert.Contains("AutomationProperties.SetName(_toggleButton", source);
        Assert.Contains("_toggleButton.ToolTip =", source);

        // Multi-field password dialogs must assign distinct AutomationProperties.Name values per PasswordBox
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        string[] multiFieldDialogs =
        {
            "src/ExamBro.Config/Views/PasswordPromptDialog.xaml",
            "src/ExamBro.Config/Views/ChangePasswordDialog.xaml",
            "src/ExamBro.Config/Views/SetupWizardDialog.xaml"
        };

        foreach (string dialogPath in multiFieldDialogs)
        {
            var doc = LoadRepoXml(dialogPath);
            var names = doc.Descendants(wpf + "PasswordBox")
                .Select(e => e.Attribute("AutomationProperties.Name")?.Value?.Trim())
                .ToList();

            Assert.True(names.Count >= 2, $"Expected multiple PasswordBox elements in {dialogPath}.");
            Assert.All(names, n => Assert.False(string.IsNullOrWhiteSpace(n)));
            Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }
    }
}
