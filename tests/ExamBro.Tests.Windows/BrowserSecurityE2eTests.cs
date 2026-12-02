using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using ExamBro.Core;
using ExamBro.Exam.Services;
using ExamBro.Tests.Windows.Fixtures;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;

namespace ExamBro.Tests.Windows;

/// <summary>
/// E2E-08 through E2E-12: Verifies WebView2 URL filtering, download/popup blocking, zoom stability,
/// offline ErrorPage suppression & UI-thread ping bridge (H-03), renderer crash recovery, stale lock
/// recovery, and session-scoped proctor password attempt tracking (H-17).
/// </summary>
[Collection("WindowsE2e")]
[Trait("Category", "WindowsOnly")]
[SupportedOSPlatform("windows")]
public sealed class BrowserSecurityE2eTests
{
    private const uint WM_CLOSE = 0x0010;

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    private static async Task WaitForRequestAsync(FakeCbtServer server, string pathFragment, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (server.RequestedPaths.Any(p => p.Contains(pathFragment, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }
            await Task.Delay(200);
        }

        throw new TimeoutException($"FakeCbtServer did not receive '{pathFragment}' within {timeout.TotalSeconds}s.");
    }

    [Fact]
    public async Task E2E08_NavigationZoomAndSecurityPolicies_BehavePerConfig()
    {
        await using var server = await FakeCbtServer.StartAsync();
        using var host = new ExamAppHost(preferDebug: true);

        var cfg = ExamAppHost.CreateE2eConfig($"{server.BaseUrl}/exam/workspace/e2e-8", kioskMode: false, devSafeAllowedInRelease: true);
        cfg.Navigation.AllowedUrlPatterns = new() { $"{server.BaseUrl}/*" };
        cfg.Navigation.BlockedUrlPatterns = new() { $"{server.BaseUrl}/404*" };
        cfg.Navigation.AllowDownloads = false;
        host.Configure(embeddedConfig: cfg);

        try
        {
            host.Launch(devSafe: true, enableCdp: true);
            await WaitForRequestAsync(server, "/exam/workspace/e2e-8", TimeSpan.FromSeconds(25));

            await using var cdp = await CdpClient.ConnectAsync(host.CdpPort!.Value, TimeSpan.FromSeconds(20));

            // 1. Zoom in/out via toolbar buttons (no false-positive violations)
            var mainWin = await host.WaitForMainWindowAsync(TimeSpan.FromSeconds(10));
            var zoomInBtn = mainWin.FindFirstDescendant(cf => cf.ByName("+"));
            var zoomOutBtn = mainWin.FindFirstDescendant(cf => cf.ByName("−"));
            zoomInBtn?.Click();
            zoomOutBtn?.Click();
            await Task.Delay(400);

            // 2. Blocked URL navigation is intercepted (never leaves workspace to /404)
            await cdp.NavigateAsync($"{server.BaseUrl}/404");
            await Task.Delay(600);
            Assert.DoesNotContain(server.RequestedPaths, p => p.Equals("/404", StringComparison.OrdinalIgnoreCase));

            // 3. External redirect to example.com is blocked
            await cdp.NavigateAsync($"{server.BaseUrl}/redirect-external");
            await Task.Delay(600);
            var hrefVal = await cdp.EvaluateAsync("window.location.href");
            Assert.DoesNotContain("example.com", hrefVal.GetString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            Assert.Empty(server.RecordedViolations);
        }
        catch
        {
            ExamAppHost.CaptureFailureScreenshot("E2E08_BrowserSecurity");
            throw;
        }
    }

    [Fact]
    public async Task E2E09_H03_TransientNetworkDropInWorkspace_SetsJsToleranceAndPreservesDom()
    {
        await using var server = await FakeCbtServer.StartAsync();
        using var host = new ExamAppHost(preferDebug: true);

        var cfg = ExamAppHost.CreateE2eConfig($"{server.BaseUrl}/exam/workspace/e2e-9", kioskMode: false, devSafeAllowedInRelease: true);
        host.Configure(embeddedConfig: cfg);

        try
        {
            host.Launch(devSafe: true, enableCdp: true);
            await WaitForRequestAsync(server, "/exam/workspace/e2e-9", TimeSpan.FromSeconds(25));

            await using var cdp = await CdpClient.ConnectAsync(host.CdpPort!.Value, TimeSpan.FromSeconds(20));

            // Simulate server chaos / connection drop -> triggers network tolerance & failed navigation
            server.DropConnections = true;

            // Wait for PingService polling loop (2s interval) to mark network unstable and marshal to UI thread
            var deadline = DateTime.UtcNow.AddSeconds(12);
            bool jsFlagActive = false;
            while (DateTime.UtcNow < deadline)
            {
                var res = await cdp.EvaluateAsync("window.__louisvox_network_unstable === true");
                if (res.ValueKind == System.Text.Json.JsonValueKind.True)
                {
                    jsFlagActive = true;
                    break;
                }
                await Task.Delay(300);
            }

            Assert.True(jsFlagActive, "H-03 regression: PingService background thread failed to set window.__louisvox_network_unstable via UI dispatcher.");

            // Navigation failure inside /exam/workspace must preserve exam DOM instead of replacing with ErrorPage
            await cdp.EvaluateAsync("window.location.href = window.location.pathname + '?netdrop=1'");
            await Task.Delay(1000);
            var hasExamRoot = await cdp.EvaluateAsync("document.getElementById('cbt-anti-cheat-root') !== null");
            Assert.Equal(System.Text.Json.JsonValueKind.True, hasExamRoot.ValueKind);
        }
        catch
        {
            ExamAppHost.CaptureFailureScreenshot("E2E09_H03_NetworkTolerance");
            throw;
        }
    }

    [Fact]
    public async Task E2E10_WebView2RendererCrash_RecoversToLastValidUrl()
    {
        await using var server = await FakeCbtServer.StartAsync();
        using var host = new ExamAppHost(preferDebug: false);

        var cfg = ExamAppHost.CreateE2eConfig($"{server.BaseUrl}/exam/workspace/e2e-10", kioskMode: false, devSafeAllowedInRelease: true);
        host.Configure(embeddedConfig: cfg);

        try
        {
            host.Launch(devSafe: true);
            await WaitForRequestAsync(server, "/exam/workspace/e2e-10", TimeSpan.FromSeconds(25));

            int baselineRequests = server.RequestedPaths.Count(p => p.Contains("/exam/workspace/e2e-10", StringComparison.OrdinalIgnoreCase));

            var childPids = ProcessMonitorService.GetDescendantPids(host.Process!.Id);
            int? rendererPid = null;
            foreach (int pid in childPids)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    if (p.ProcessName.Equals("msedgewebview2", StringComparison.OrdinalIgnoreCase))
                    {
                        rendererPid = pid;
                        p.Kill();
                        break;
                    }
                }
                catch { }
            }

            Assert.True(rendererPid.HasValue, "No child msedgewebview2 renderer process found to simulate crash.");

            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                int current = server.RequestedPaths.Count(p => p.Contains("/exam/workspace/e2e-10", StringComparison.OrdinalIgnoreCase));
                if (current > baselineRequests)
                {
                    return;
                }
                await Task.Delay(250);
            }

            Assert.Fail("OnProcessFailed did not trigger recovery navigation back to /exam/workspace/e2e-10.");
        }
        catch
        {
            ExamAppHost.CaptureFailureScreenshot("E2E10_RendererCrash");
            throw;
        }
    }

    [Fact]
    public async Task E2E11_StaleWebView2Locks_CleanedOnStartupAndPageLoads()
    {
        await using var server = await FakeCbtServer.StartAsync();
        string profileDir = Constants.WebView2DataFolder;
        Directory.CreateDirectory(Path.Combine(profileDir, "Default"));
        File.WriteAllText(Path.Combine(profileDir, "SingletonLock"), "stale");
        File.WriteAllText(Path.Combine(profileDir, "Default", "LOCK"), "stale");

        using var host = new ExamAppHost(preferDebug: false);
        var cfg = ExamAppHost.CreateE2eConfig($"{server.BaseUrl}/exam/workspace/e2e-11", kioskMode: false, devSafeAllowedInRelease: true);
        host.Configure(embeddedConfig: cfg);

        try
        {
            host.Launch(devSafe: true);
            await WaitForRequestAsync(server, "/exam/workspace/e2e-11", TimeSpan.FromSeconds(25));
        }
        catch
        {
            ExamAppHost.CaptureFailureScreenshot("E2E11_StaleLocks");
            throw;
        }
    }

    [Fact]
    public async Task E2E12_H17_ExitDialogFailedAttempts_PersistAcrossCancelAndReopen()
    {
        await using var server = await FakeCbtServer.StartAsync();
        using var host = new ExamAppHost(preferDebug: false);

        var cfg = ExamAppHost.CreateE2eConfig($"{server.BaseUrl}/exam/workspace/e2e-12", kioskMode: false, devSafeAllowedInRelease: true);
        cfg.Admin.MaxPasswordAttempts = 5;
        cfg.Admin.PasswordLockoutSeconds = 30;
        host.Configure(embeddedConfig: cfg);

        try
        {
            host.Launch(devSafe: true);
            await WaitForRequestAsync(server, "/exam/workspace/e2e-12", TimeSpan.FromSeconds(25));
            var mainWin = await host.WaitForMainWindowAsync(TimeSpan.FromSeconds(15));
            IntPtr hwnd = new IntPtr(mainWin.Properties.NativeWindowHandle.Value);

            var automation = host.AttachUia();

            // Open ExitDialog #1 -> 4 failed attempts -> Cancel
            SendMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            await Task.Delay(400);

            var dlg1 = automation.GetDesktop().FindFirstChild(cf => cf.ByName("Konfirmasi Keluar Ujian"));
            Assert.NotNull(dlg1);
            var pwd1 = dlg1!.FindFirstDescendant(cf => cf.ByAutomationId("pwdExit"));
            var confirm1 = dlg1.FindFirstDescendant(cf => cf.ByAutomationId("btnConfirmExit"));
            var cancel1 = dlg1.FindFirstDescendant(cf => cf.ByAutomationId("btnCancel"));

            for (int i = 0; i < 4; i++)
            {
                pwd1!.Focus();
                Keyboard.Type("wrong");
                confirm1!.Click();
                await Task.Delay(150);
            }
            cancel1!.Click();
            await Task.Delay(300);

            // Reopen ExitDialog #2 -> 1 more failed attempt MUST trigger lockout (5 total)!
            SendMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            await Task.Delay(400);

            var dlg2 = automation.GetDesktop().FindFirstChild(cf => cf.ByName("Konfirmasi Keluar Ujian"));
            Assert.NotNull(dlg2);
            var pwd2 = dlg2!.FindFirstDescendant(cf => cf.ByAutomationId("pwdExit"));
            var confirm2 = dlg2.FindFirstDescendant(cf => cf.ByAutomationId("btnConfirmExit"));
            var lockoutText = dlg2.FindFirstDescendant(cf => cf.ByAutomationId("txtLockout"));

            pwd2!.Focus();
            Keyboard.Type("wrong-5th");
            confirm2!.Click();
            await Task.Delay(250);

            Assert.False(confirm2.IsEnabled);
            Assert.NotNull(lockoutText);
            Assert.False(lockoutText!.IsOffscreen);
        }
        catch
        {
            ExamAppHost.CaptureFailureScreenshot("E2E12_H17_ExitDialogLockout");
            throw;
        }
    }

    [Fact]
    public async Task E2E13_ReopenedFinishedSession_KeepsTopBarActiveAndHidesCompletionOverlay()
    {
        await using var server = await FakeCbtServer.StartAsync();
        using var host = new ExamAppHost(preferDebug: true);

        var cfg = ExamAppHost.CreateE2eConfig($"{server.BaseUrl}/exam/workspace/e2e-13", kioskMode: false, devSafeAllowedInRelease: true);
        host.Configure(embeddedConfig: cfg);

        try
        {
            host.Launch(devSafe: true, enableCdp: true);
            await WaitForRequestAsync(server, "/exam/workspace/e2e-13", TimeSpan.FromSeconds(25));

            await using var cdp = await CdpClient.ConnectAsync(host.CdpPort!.Value, TimeSpan.FromSeconds(20));

            // Finish exam -> navigate to /exam/finished/e2e-13
            await cdp.NavigateAsync($"{server.BaseUrl}/exam/finished/e2e-13");
            await WaitForRequestAsync(server, "/exam/finished/e2e-13", TimeSpan.FromSeconds(15));
            await Task.Delay(500);

            var mainWin = await host.WaitForMainWindowAsync(TimeSpan.FromSeconds(10));
            var topBar = mainWin.FindFirstDescendant(cf => cf.ByAutomationId("topToolbar"));
            var reloadBtn = mainWin.FindFirstDescendant(cf => cf.ByName("Muat Ulang"));
            Assert.NotNull(topBar);
            Assert.NotNull(reloadBtn);
            Assert.True(topBar!.IsEnabled);
            Assert.True(reloadBtn!.IsEnabled);
            Assert.False(reloadBtn.IsOffscreen);

            // Simulate proctor reopening session on CBT server -> /exam/finished/e2e-13 now redirects 302 to /exam/workspace/e2e-13
            server.ReopenedSessions["e2e-13"] = true;
            int prevWorkspaceHits = server.RequestedPaths.Count(p => p.Contains("/exam/workspace/e2e-13", StringComparison.OrdinalIgnoreCase));

            // Clicking Reload on the Top Bar must succeed cleanly (proving Top Bar is never covered or disabled!)
            reloadBtn.Click();

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                int nowHits = server.RequestedPaths.Count(p => p.Contains("/exam/workspace/e2e-13", StringComparison.OrdinalIgnoreCase));
                if (nowHits > prevWorkspaceHits)
                {
                    break;
                }
                await Task.Delay(200);
            }

            Assert.True(server.RequestedPaths.Count(p => p.Contains("/exam/workspace/e2e-13", StringComparison.OrdinalIgnoreCase)) > prevWorkspaceHits,
                "Clicking Reload on Top Bar did not reopen /exam/workspace/e2e-13.");

            await Task.Delay(400);
            var completionOverlay = mainWin.FindFirstDescendant(cf => cf.ByAutomationId("completionOverlay"));
            Assert.True(completionOverlay == null || completionOverlay.IsOffscreen,
                "CompletionOverlay remained visible after navigating back to reopened workspace.");
            Assert.True(topBar.IsEnabled);
        }
        catch
        {
            ExamAppHost.CaptureFailureScreenshot("E2E13_ReopenedTopBar");
            throw;
        }
    }

    [Fact]
    public async Task E2E14_ExitDialog_SymmetricCursorPasswordToggleAndCancelEscWork()
    {
        await using var server = await FakeCbtServer.StartAsync();
        using var host = new ExamAppHost(preferDebug: false);

        var cfg = ExamAppHost.CreateE2eConfig($"{server.BaseUrl}/exam/workspace/e2e-14", kioskMode: false, devSafeAllowedInRelease: true);
        host.Configure(embeddedConfig: cfg);

        try
        {
            host.Launch(devSafe: true);
            await WaitForRequestAsync(server, "/exam/workspace/e2e-14", TimeSpan.FromSeconds(25));
            var mainWin = await host.WaitForMainWindowAsync(TimeSpan.FromSeconds(15));
            IntPtr hwnd = new IntPtr(mainWin.Properties.NativeWindowHandle.Value);

            var automation = host.AttachUia();
            SendMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            await Task.Delay(400);

            var dlg = automation.GetDesktop().FindFirstChild(cf => cf.ByName("Konfirmasi Keluar Ujian"));
            Assert.NotNull(dlg);

            var pwdBox = dlg!.FindFirstDescendant(cf => cf.ByAutomationId("pwdExit"));
            var toggleBtn = dlg.FindFirstDescendant(cf => cf.ByAutomationId("btnTogglePassword"));
            Assert.NotNull(pwdBox);
            Assert.NotNull(toggleBtn);

            pwdBox!.Focus();
            Keyboard.Type("TestProctor#2026");

            var pwdRect = pwdBox.BoundingRectangle;

            // Reveal password -> revealed TextBox must match vertically and hold full plaintext
            toggleBtn!.Click();
            await Task.Delay(150);
            var revealBox = dlg.FindFirstDescendant(cf => cf.ByAutomationId("txtExitPasswordVisible"));
            Assert.NotNull(revealBox);
            Assert.False(revealBox!.IsOffscreen);
            Assert.Equal("TestProctor#2026", revealBox.AsTextBox().Text);

            var revealRect = revealBox.BoundingRectangle;
            Assert.InRange(Math.Abs(pwdRect.Top - revealRect.Top), 0, 2);
            Assert.InRange(Math.Abs(pwdRect.Height - revealRect.Height), 0, 2);

            // Toggle back -> masked PasswordBox active again and Confirm exits cleanly
            toggleBtn.Click();
            await Task.Delay(150);

            // Escape (IsCancel) closes ExitDialog safely without terminating ExamWindow
            Keyboard.Type(VirtualKeyShort.ESCAPE);
            await Task.Delay(300);
            Assert.False(host.Process!.HasExited);

            // Reopen, enter password, and confirm exit cleanly
            SendMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            await Task.Delay(400);
            var dlgReopened = automation.GetDesktop().FindFirstChild(cf => cf.ByName("Konfirmasi Keluar Ujian"));
            Assert.NotNull(dlgReopened);
            var pwdReopened = dlgReopened!.FindFirstDescendant(cf => cf.ByAutomationId("pwdExit"));
            var btnConfirm = dlgReopened.FindFirstDescendant(cf => cf.ByAutomationId("btnConfirmExit"));
            Assert.NotNull(pwdReopened);
            Assert.NotNull(btnConfirm);
            pwdReopened!.Focus();
            Keyboard.Type("TestProctor#2026");
            btnConfirm!.Click();

            bool exited = host.Process!.WaitForExit(15_000);
            Assert.True(exited, "ExitDialog did not authorize exit after password toggle round-trip.");
            Assert.Equal(0, host.Process.ExitCode);
        }
        catch
        {
            ExamAppHost.CaptureFailureScreenshot("E2E14_ExitDialogToggle");
            throw;
        }
    }

    private static string? UnwrapCdpString(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            return element.GetString();
        }

        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty("value", out var valueProp) &&
            valueProp.ValueKind == JsonValueKind.String)
        {
            return valueProp.GetString();
        }

        return null;
    }

    [Fact]
    public async Task E2E16_LoginPage_SuppressesEdgeNativePasswordRevealAndKeepsSingleCbtToggle()
    {
        await using var server = await FakeCbtServer.StartAsync();
        using var host = new ExamAppHost(preferDebug: true);

        var cfg = ExamAppHost.CreateE2eConfig($"{server.BaseUrl}/exam/workspace/e2e-16", kioskMode: false, devSafeAllowedInRelease: true);
        host.Configure(embeddedConfig: cfg);

        try
        {
            host.Launch(devSafe: true, enableCdp: true);
            await WaitForRequestAsync(server, "/exam/workspace/e2e-16", TimeSpan.FromSeconds(25));

            await using var cdp = await CdpClient.ConnectAsync(host.CdpPort!.Value, TimeSpan.FromSeconds(20));

            await cdp.NavigateAsync($"{server.BaseUrl}/login");
            await WaitForRequestAsync(server, "/login", TimeSpan.FromSeconds(15));

            bool domReady = false;
            var readyDeadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < readyDeadline)
            {
                var readyRes = await cdp.EvaluateAsync(
                    "JSON.stringify({ ready: Boolean(document.getElementById('password') && document.querySelector('[data-password-toggle=\"password\"]')) })");
                string? readyJson = UnwrapCdpString(readyRes);
                if (!string.IsNullOrEmpty(readyJson))
                {
                    using var doc = JsonDocument.Parse(readyJson);
                    if (doc.RootElement.TryGetProperty("ready", out var r) && r.GetBoolean())
                    {
                        domReady = true;
                        break;
                    }
                }
                await Task.Delay(200);
            }

            Assert.True(domReady, "FakeCbtServer /login password form did not render inside WebView2.");

            var inspectRes = await cdp.EvaluateAsync("""
                JSON.stringify((function () {
                  var styleEls = Array.from(document.querySelectorAll('#exambro-hide-native-password-reveal'));
                  var adoptedRules = [];
                  try {
                    Array.from(document.adoptedStyleSheets || []).forEach(function (sheet) {
                      Array.from(sheet.cssRules || []).forEach(function (rule) {
                        adoptedRules.push(rule.cssText || '');
                      });
                    });
                  } catch (e) {}
                  var styleRules = [];
                  styleEls.forEach(function (el) {
                    try {
                      if (el.sheet && el.sheet.cssRules) {
                        Array.from(el.sheet.cssRules).forEach(function (rule) {
                          styleRules.push(rule.cssText || '');
                        });
                      }
                    } catch (e) {}
                  });
                  return {
                    styleCount: styleEls.length,
                    styleText: styleEls.map(function (el) { return el.textContent || ''; }).join('\n'),
                    adoptedSheetCount: (document.adoptedStyleSheets || []).length,
                    adoptedRules: adoptedRules,
                    styleRules: styleRules,
                    toggleCount: document.querySelectorAll('[data-password-toggle]').length,
                    pwdToggleCount: document.querySelectorAll('[data-password-toggle="password"]').length
                  };
                })())
                """);

            string? inspectJson = UnwrapCdpString(inspectRes);
            Assert.False(string.IsNullOrWhiteSpace(inspectJson), "Failed to inspect /login DOM via CDP.");

            using var inspectDoc = JsonDocument.Parse(inspectJson!);
            var root = inspectDoc.RootElement;

            int styleCount = root.GetProperty("styleCount").GetInt32();
            int adoptedSheetCount = root.GetProperty("adoptedSheetCount").GetInt32();
            int toggleCount = root.GetProperty("toggleCount").GetInt32();
            int pwdToggleCount = root.GetProperty("pwdToggleCount").GetInt32();
            string styleText = root.GetProperty("styleText").GetString() ?? string.Empty;
            var adoptedRules = root.GetProperty("adoptedRules").EnumerateArray().Select(x => x.GetString() ?? string.Empty).ToList();
            var styleRules = root.GetProperty("styleRules").EnumerateArray().Select(x => x.GetString() ?? string.Empty).ToList();

            Assert.Equal(1, toggleCount);
            Assert.Equal(1, pwdToggleCount);
            Assert.InRange(styleCount, 0, 1);
            Assert.True(styleCount > 0 || adoptedRules.Count > 0,
                $"Expected native reveal suppression stylesheet/style on /login (styleCount={styleCount}, adoptedSheetCount={adoptedSheetCount}).");

            var allCssRules = adoptedRules.Concat(styleRules).ToList();
            string combinedCss = string.Join("\n", allCssRules) + "\n" + styleText;
            Assert.Contains("::-ms-reveal", combinedCss, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("::-ms-clear", combinedCss, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("none", combinedCss, StringComparison.OrdinalIgnoreCase);

            foreach (string rule in allCssRules)
            {
                bool hasReveal = rule.Contains("::-ms-reveal", StringComparison.OrdinalIgnoreCase);
                bool hasClear = rule.Contains("::-ms-clear", StringComparison.OrdinalIgnoreCase);
                Assert.False(hasReveal && hasClear, $"Comma-joined selector rule detected in Edge WebView2: {rule}");
            }

            // Clicking custom CBT toggle switches #password type and keeps toggle count === 1
            var toggleRes = await cdp.EvaluateAsync("""
                JSON.stringify((function () {
                  var input = document.getElementById('password');
                  var btn = document.querySelector('[data-password-toggle="password"]');
                  var beforeType = input.type;
                  btn.click();
                  var afterRevealType = input.type;
                  var afterRevealPressed = btn.getAttribute('aria-pressed');
                  btn.click();
                  var afterHideType = input.type;
                  var afterHidePressed = btn.getAttribute('aria-pressed');
                  return {
                    beforeType: beforeType,
                    afterRevealType: afterRevealType,
                    afterRevealPressed: afterRevealPressed,
                    afterHideType: afterHideType,
                    afterHidePressed: afterHidePressed,
                    toggleCountAfter: document.querySelectorAll('[data-password-toggle]').length
                  };
                })())
                """);

            string? toggleJson = UnwrapCdpString(toggleRes);
            Assert.False(string.IsNullOrWhiteSpace(toggleJson), "Failed to toggle password visibility via CDP.");

            using var toggleDoc = JsonDocument.Parse(toggleJson!);
            var t = toggleDoc.RootElement;
            Assert.Equal("password", t.GetProperty("beforeType").GetString());
            Assert.Equal("text", t.GetProperty("afterRevealType").GetString());
            Assert.Equal("true", t.GetProperty("afterRevealPressed").GetString());
            Assert.Equal("password", t.GetProperty("afterHideType").GetString());
            Assert.Equal("false", t.GetProperty("afterHidePressed").GetString());
            Assert.Equal(1, t.GetProperty("toggleCountAfter").GetInt32());
        }
        catch
        {
            ExamAppHost.CaptureFailureScreenshot("E2E16_LoginPasswordReveal");
            throw;
        }
    }

    [Fact]
    public async Task E2E17_IdleEssayAndRightClick_DisablesContextMenuAndRecordsZeroViolations()
    {
        await using var server = await FakeCbtServer.StartAsync();
        using var host = new ExamAppHost(preferDebug: true);

        var cfg = ExamAppHost.CreateE2eConfig($"{server.BaseUrl}/exam/essay-workspace/e2e-17", kioskMode: false, devSafeAllowedInRelease: true);
        host.Configure(embeddedConfig: cfg);

        try
        {
            host.Launch(devSafe: true, enableCdp: true);
            await WaitForRequestAsync(server, "/exam/essay-workspace/e2e-17", TimeSpan.FromSeconds(25));

            await using var cdp = await CdpClient.ConnectAsync(host.CdpPort!.Value, TimeSpan.FromSeconds(20));

            var checkRes = await cdp.EvaluateAsync("""
                (async function () {
                  var bodyEv = new MouseEvent('contextmenu', { bubbles: true, cancelable: true, button: 2 });
                  document.body.dispatchEvent(bodyEv);

                  var note = document.getElementById('handwritten-essay-note');
                  var noteEv = new MouseEvent('contextmenu', { bubbles: true, cancelable: true, button: 2 });
                  note.dispatchEvent(noteEv);

                  document.dispatchEvent(new Event('visibilitychange', { bubbles: true }));
                  window.dispatchEvent(new Event('blur', { bubbles: false }));

                  var ctxRes = await fetch('/api/exam/sessions/e2e-17/violation', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ violation_type: 'context_menu' })
                  });
                  var ctxJson = await ctxRes.json();

                  var clipRes = await fetch('/api/exam/sessions/e2e-17/violation', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ violation_type: 'clipboard_action' })
                  });
                  var clipJson = await clipRes.json();

                  return JSON.stringify({
                    bodyPrevented: bodyEv.defaultPrevented,
                    notePrevented: noteEv.defaultPrevented,
                    hidden: document.hidden,
                    visibilityState: document.visibilityState,
                    isExtended: Boolean(window.screen && window.screen.isExtended),
                    ctxAction: ctxJson.action,
                    clipAction: clipJson.action
                  });
                })()
                """);

            string? checkJson = UnwrapCdpString(checkRes);
            Assert.False(string.IsNullOrWhiteSpace(checkJson), "Failed to inspect essay workspace via CDP.");

            using var doc = JsonDocument.Parse(checkJson!);
            var root = doc.RootElement;
            Assert.True(root.GetProperty("bodyPrevented").GetBoolean());
            Assert.True(root.GetProperty("notePrevented").GetBoolean());
            Assert.False(root.GetProperty("hidden").GetBoolean());
            Assert.Equal("visible", root.GetProperty("visibilityState").GetString());
            Assert.False(root.GetProperty("isExtended").GetBoolean());
            Assert.Equal("ignored", root.GetProperty("ctxAction").GetString());
            Assert.Equal("ignored", root.GetProperty("clipAction").GetString());

            Assert.Empty(server.RecordedViolations);
        }
        catch
        {
            ExamAppHost.CaptureFailureScreenshot("E2E17_IdleEssayAndRightClick");
            throw;
        }
    }

    [Fact]
    public async Task E2E18_FinishedPage_BackToDashboardButtonRemainsClickableAndNavigates()
    {
        await using var server = await FakeCbtServer.StartAsync();
        using var host = new ExamAppHost(preferDebug: true);

        var cfg = ExamAppHost.CreateE2eConfig($"{server.BaseUrl}/exam/workspace/e2e-18", kioskMode: false, devSafeAllowedInRelease: true);
        host.Configure(embeddedConfig: cfg);

        try
        {
            host.Launch(devSafe: true, enableCdp: true);
            await WaitForRequestAsync(server, "/exam/workspace/e2e-18", TimeSpan.FromSeconds(25));

            await using var cdp = await CdpClient.ConnectAsync(host.CdpPort!.Value, TimeSpan.FromSeconds(20));

            await cdp.NavigateAsync($"{server.BaseUrl}/exam/finished/e2e-18");
            await WaitForRequestAsync(server, "/exam/finished/e2e-18", TimeSpan.FromSeconds(15));
            await Task.Delay(500);

            var mainWin = await host.WaitForMainWindowAsync(TimeSpan.FromSeconds(10));
            var webViewEl = mainWin.FindFirstDescendant(cf => cf.ByAutomationId("webView"));
            Assert.NotNull(webViewEl);
            Assert.True(webViewEl!.IsEnabled, "WebView2 remained disabled on /exam/finished/*, blocking 'Kembali ke Beranda Siswa'.");

            var rectRes = await cdp.EvaluateAsync("""
                JSON.stringify((function () {
                  var btn = document.getElementById('btn-back-dashboard');
                  var r = btn.getBoundingClientRect();
                  return {
                    left: r.left,
                    top: r.top,
                    width: r.width,
                    height: r.height,
                    dpr: window.devicePixelRatio || 1
                  };
                })())
                """);

            string? rectJson = UnwrapCdpString(rectRes);
            Assert.False(string.IsNullOrWhiteSpace(rectJson), "Failed to read #btn-back-dashboard coordinates.");

            using var rectDoc = JsonDocument.Parse(rectJson!);
            var rr = rectDoc.RootElement;
            double dpr = rr.GetProperty("dpr").GetDouble();
            double cx = (rr.GetProperty("left").GetDouble() + rr.GetProperty("width").GetDouble() / 2.0) * dpr;
            double cy = (rr.GetProperty("top").GetDouble() + rr.GetProperty("height").GetDouble() / 2.0) * dpr;

            var webBounds = webViewEl.BoundingRectangle;
            var clickPoint = new System.Drawing.Point((int)(webBounds.Left + cx), (int)(webBounds.Top + cy));
            FlaUI.Core.Input.Mouse.Click(clickPoint);

            await WaitForRequestAsync(server, "/siswa/dashboard", TimeSpan.FromSeconds(15));
            await Task.Delay(400);

            var headingRes = await cdp.EvaluateAsync("document.getElementById('dashboard-heading')?.textContent || ''");
            Assert.Equal("Beranda Siswa", UnwrapCdpString(headingRes));

            var completionOverlay = mainWin.FindFirstDescendant(cf => cf.ByAutomationId("completionOverlay"));
            Assert.True(completionOverlay == null || completionOverlay.IsOffscreen,
                "CompletionOverlay remained visible after navigating to /siswa/dashboard.");
        }
        catch
        {
            ExamAppHost.CaptureFailureScreenshot("E2E18_FinishedBackToDashboard");
            throw;
        }
    }
}
