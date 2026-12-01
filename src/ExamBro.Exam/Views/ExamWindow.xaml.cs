using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using ExamBro.Core;
using ExamBro.Core.Models;
using ExamBro.Core.Navigation;
using ExamBro.Core.Network;
using ExamBro.Core.Validation;
using ExamBro.Exam.Services;
using ExamBro.Exam.ViewModels;
using Serilog;

namespace ExamBro.Exam.Views;

/// <summary>
/// Interaction logic for ExamWindow.xaml.
/// The primary kiosk window orchestrating WebView2 runtime security, hardware defenses,
/// background policy enforcement, and student interaction overlays.
/// </summary>
public partial class ExamWindow : Window
{
    private static readonly ILogger Log = Serilog.Log.ForContext<ExamWindow>();

    private readonly ExamConfig _config;
    private readonly bool _isDevSafe;
    private readonly string? _urlOverride;
    private readonly ExamViewModel _viewModel;

    // Security Services
    private KioskLockService? _kioskLock;
    private KeyboardHookService? _keyboardHook;
    private FocusGuardService? _focusGuard;
    private ProcessMonitorService? _processMonitor;
    private ClipboardService? _clipboardService;
    private ScreenProtectionService? _screenProtection;
    private ViolationManager? _violationManager;

    private IntPtr _hwnd = IntPtr.Zero;
    private string _resolvedStartUrl = string.Empty;
    private string _lastValidUrl = string.Empty;
    private volatile bool _isClosingCleanly;
    private readonly ExamBro.Core.Security.PasswordAttemptTracker _exitAttemptTracker = new();
    private readonly ExamOverlayStateTracker _overlayTracker = new();

    public ExamWindow(ExamConfig config, bool isDevSafe = false, string? urlOverride = null)
    {
        InitializeComponent();

        _config = config;
        _isDevSafe = isDevSafe;
        _urlOverride = urlOverride;

        _viewModel = new ExamViewModel(_config);
        DataContext = _viewModel;

        Title = _viewModel.AppTitle;
        if (_viewModel.LogoImage != null)
        {
            Icon = _viewModel.LogoImage;
        }

        // Wire ViewModel Commands
        _viewModel.GoBackRequested += OnGoBackRequested;
        _viewModel.GoForwardRequested += OnGoForwardRequested;
        _viewModel.ReloadRequested += OnReloadRequested;
        _viewModel.GoHomeRequested += OnGoHomeRequested;
        _viewModel.ZoomFactorChangeRequested += OnZoomFactorChangeRequested;
        _viewModel.RequestExitRequested += ShowExitConfirmation;

        // Overlay Events
        warningOverlay.Dismissed += OnWarningOverlayDismissed;
        lockScreen.Initialize(_config);
        lockScreen.Unlocked += OnLockScreenUnlocked;
        completionOverlay.ExitRequested += ShowExitConfirmation;

        Loaded += OnWindowLoaded;
        Closing += OnWindowClosing;
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var helper = new WindowInteropHelper(this);
            _hwnd = helper.Handle;

            Log.Information("ExamWindow loaded. HWND: 0x{Hwnd:X}, DevSafe: {DevSafe}", _hwnd.ToInt64(), _isDevSafe);

            // Multi-layer defense: Win32 message hook for blocking F10, SC_KEYMENU, and app commands
            var source = HwndSource.FromHwnd(_hwnd);
            source?.AddHook(WndProc);

            if (Application.Current != null)
            {
                Application.Current.SessionEnding += OnApplicationSessionEnding;
            }

            // 1. Resolve and prepare Start URL
            PrepareStartUrl();

            _viewModel.PingService.UpdateTargetFromUrl(_resolvedStartUrl);
            _viewModel.PingService.PingUpdated += OnPingStatusChanged;

            // 2. Initialize Security Services
            InitializeSecurityServices();

            // 3. Initialize WebView2 Browser Engine
            await InitializeWebView2Async();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Unhandled exception during ExamWindow load");
            if (!_isClosingCleanly)
            {
                ShowErrorPage();
            }
        }
    }

    private void OnPingStatusChanged(PingStatus status)
    {
        bool toleranceActive = _viewModel.PingService.TolerancePolicy.IsToleranceActive();
        SetWebNetworkTolerance(toleranceActive);
    }

    private void PrepareStartUrl()
    {
        string rawUrl = (!string.IsNullOrWhiteSpace(_urlOverride) && (_config.General.AllowCommandLineOverride || _isDevSafe))
            ? _urlOverride
            : _config.General.StartUrl;

        _resolvedStartUrl = UrlMatcher.ResolveStartUrl(
            rawUrl,
            _config.General.PlaceholderUsername ? Environment.UserName : null,
            _config.General.PlaceholderMachine ? Environment.MachineName : null);

        // Auto-allow start URL host and authority if configured (including ports like :8000)
        if (_config.Navigation.AutoAllowStartUrlHost)
        {
            string hostPattern = UrlMatcher.BuildHostPattern(_resolvedStartUrl);
            if (!_config.Navigation.AllowedUrlPatterns.Contains(hostPattern, StringComparer.OrdinalIgnoreCase))
            {
                _config.Navigation.AllowedUrlPatterns.Insert(0, hostPattern);
                Log.Information("Auto-allowed start host pattern: {Pattern}", hostPattern);
            }

            if (Uri.TryCreate(_resolvedStartUrl, UriKind.Absolute, out Uri? uri))
            {
                string wildcardAuth = $"*://{uri.Authority}/*";
                if (!_config.Navigation.AllowedUrlPatterns.Contains(wildcardAuth, StringComparer.OrdinalIgnoreCase))
                {
                    _config.Navigation.AllowedUrlPatterns.Insert(0, wildcardAuth);
                }
                string wildcardHost = $"*://{uri.Host}/*";
                if (!_config.Navigation.AllowedUrlPatterns.Contains(wildcardHost, StringComparer.OrdinalIgnoreCase))
                {
                    _config.Navigation.AllowedUrlPatterns.Insert(0, wildcardHost);
                }
            }
        }

        _lastValidUrl = _resolvedStartUrl;
        _viewModel.UpdateUrl(_resolvedStartUrl);
    }

    private void InitializeSecurityServices()
    {
        _violationManager = new ViolationManager(_config);
        _violationManager.ShowWarning += (type, msg, count) =>
        {
            RunOnUiThread(() => ShowWarningOverlay(msg, count));
        };
        _violationManager.ShowLockScreen += (type, reason) =>
        {
            RunOnUiThread(() => ShowLockOverlay(reason));
        };
        _violationManager.RequestTerminate += (type, reason) =>
        {
            RunOnUiThread(() =>
            {
                Log.Warning("Session terminated by ViolationManager: {Reason}", reason);
                CloseGracefully();
            });
        };

        // Kiosk lockdown (taskbar, policies) - skip if dev-safe
        if (!_isDevSafe && _config.Security.KioskMode)
        {
            _kioskLock = new KioskLockService();
            _kioskLock.Engage(_config);
        }

        // Low-level keyboard hook
        if (!_isDevSafe)
        {
            _keyboardHook = new KeyboardHookService(_config);
            _keyboardHook.BlockedKeyDetected += desc =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (_isClosingCleanly) return;
                    _violationManager.RecordViolation(ViolationEventType.BlockedKey, desc);
                    NotifyWebAntiCheatViolation("window_blur", $"Kombinasi tombol terlarang: {desc}");
                });
            };
            _keyboardHook.ExitShortcutRequested += () =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (_isClosingCleanly) return;
                    ShowExitConfirmation();
                });
            };
            _keyboardHook.Start();
        }

        // Window Focus Guard
        if (!_isDevSafe)
        {
            _focusGuard = new FocusGuardService();
            _focusGuard.DesktopSwitched += () =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (_isClosingCleanly) return;
                    _violationManager.RecordViolation(ViolationEventType.BlockedKey, "Kombinasi Ctrl + Alt + Delete (SAS Desktop Switch)");
                    NotifyWebAntiCheatViolation("window_blur", "Kombinasi tombol terlarang: Ctrl + Alt + Delete");
                });
            };
            _focusGuard.FocusLost += () =>
            {
                // Reclaim focus silently without penalizing the student or recording a violation
                Log.Information("Focus lost to foreign window, reclaiming focus silently without penalty.");
                _keyboardHook?.RefreshHook();
            };
            _focusGuard.Start(_hwnd);
        }

        // Background Process Scanner
        _processMonitor = new ProcessMonitorService(_config);
        _processMonitor.BlockedProcessDetected += (name, pid) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_isClosingCleanly) return;
                _violationManager.RecordViolation(ViolationEventType.BlockedProcess, $"{name} (PID: {pid})");
                NotifyWebAntiCheatSevereViolation($"Aplikasi terlarang terdeteksi di Windows: {name} (PID: {pid})");
            });
        };
        _processMonitor.Start();

        // Clipboard Protection
        _clipboardService = new ClipboardService(_config);
        _clipboardService.ClipboardViolationDetected += () =>
        {
            _violationManager.RecordViolation(ViolationEventType.ClipboardAttempt);
            NotifyWebAntiCheatViolation("clipboard_action", "Akses clipboard sistem terdeteksi");
        };
        _clipboardService.Initialize(_hwnd);

        // Hardware Screen Protection & Multi-monitor enforcement
        _screenProtection = new ScreenProtectionService(_config);
        if (!_isDevSafe)
        {
            _screenProtection.ApplyCaptureProtection(_hwnd);
            _screenProtection.EnforceMonitorPolicy(msg =>
            {
                _violationManager.RecordViolation(ViolationEventType.MultiMonitor, msg);
                NotifyWebAntiCheatViolation("multi_monitor", msg);
            });
        }
    }

    private async Task InitializeWebView2Async()
    {
        string dataFolder = Constants.WebView2DataFolder;
        // Valid Chromium arguments only (NO --inprivate or --user-agent-product which cause E_INVALIDARG)
        string additionalArgs = "--disable-session-crashed-bubble --hide-crash-restore-bubble --no-recovery-component --disable-features=Translate,OptimizationHints,RestoreTabs --ignore-certificate-errors --ignore-certificate-errors-spki-list --allow-insecure-localhost";
#if DEBUG
        if (string.Equals(Environment.GetEnvironmentVariable("EXAMBRO_E2E"), "1", StringComparison.Ordinal) &&
            int.TryParse(Environment.GetEnvironmentVariable("EXAMBRO_E2E_CDP_PORT"), out int cdpPort) &&
            cdpPort is >= 1024 and <= 65535)
        {
            additionalArgs += $" --remote-debugging-port={cdpPort}";
        }
#endif

        try
        {
            // Set dark background color immediately so webView never renders as a blinding white rectangle
            webView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 15, 23, 42);
        }
        catch { }

        CleanupStaleWebView2Locks(dataFolder);

        bool initialized = false;
        try
        {
            Log.Information("Initializing WebView2 browser environment with projectCBT synchronization...");
            var envOptions = new CoreWebView2EnvironmentOptions(additionalArgs);
            var env = await CoreWebView2Environment.CreateAsync(null, dataFolder, envOptions);
            await webView.EnsureCoreWebView2Async(env);
            initialized = true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Initial WebView2 environment creation failed. Purging crash artifacts from sudden shutdown and retrying...");
            try
            {
                if (Directory.Exists(dataFolder))
                {
                    try { Directory.Delete(dataFolder, recursive: true); } catch { }
                }

                // If primary profile directory is still locked after hard power-off, use a clean fallback directory
                if (Directory.Exists(dataFolder))
                {
                    CleanupStaleWebView2Locks(dataFolder);
                    string fallbackFolder = $"{dataFolder}_Recovery";
                    try
                    {
                        if (Directory.Exists(fallbackFolder))
                            Directory.Delete(fallbackFolder, recursive: true);
                    }
                    catch { }
                    CleanupStaleWebView2Locks(fallbackFolder);
                    dataFolder = fallbackFolder;
                }

                var envOptions = new CoreWebView2EnvironmentOptions(additionalArgs);
                var env = await CoreWebView2Environment.CreateAsync(null, dataFolder, envOptions);
                await webView.EnsureCoreWebView2Async(env);
                initialized = true;
            }
            catch (Exception retryEx)
            {
                Log.Error(retryEx, "Fatal failure initializing WebView2 engine after crash recovery");
                ShowErrorPage();
                return;
            }
        }

        if (_isClosingCleanly || !initialized || webView.CoreWebView2 == null)
        {
            if (!_isClosingCleanly)
            {
                Log.Error("WebView2 failed to initialize CoreWebView2");
                ShowErrorPage();
            }
            return;
        }

        try
        {
            ConfigureWebViewSettings();
            AttachWebViewEvents();

            // Inject projectCBT JavaScript bridge before document creation
            await InjectProjectCbtBridgeAsync();
            if (_isClosingCleanly || webView.CoreWebView2 == null) return;

            // Apply CBT Audio volume and mute settings
            await ApplyAudioSettingsAsync();
            if (_isClosingCleanly || webView.CoreWebView2 == null) return;

            // Clear cache and cookies for privacy isolation asynchronously without blocking navigation
            try
            {
                _ = webView.CoreWebView2.Profile.ClearBrowsingDataAsync();
            }
            catch { }

            Log.Information("Navigating to start URL: {Url}", _resolvedStartUrl);
            webView.CoreWebView2.Navigate(_resolvedStartUrl);
        }
        catch (Exception ex)
        {
            if (!_isClosingCleanly)
            {
                Log.Error(ex, "Failed configuring WebView2 after initialization");
                ShowErrorPage();
            }
        }
    }

    internal static string GetCbtBridgeScript()
    {
        var assembly = typeof(ExamWindow).Assembly;
        using var stream = assembly.GetManifestResourceStream("ExamBro.Exam.Resources.cbt-bridge.js")
            ?? throw new InvalidOperationException("Embedded resource ExamBro.Exam.Resources.cbt-bridge.js not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private async Task InjectProjectCbtBridgeAsync()
    {
        await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
            WebViewPasswordUiPolicy.GetSuppressNativeRevealScript());
        if (_isClosingCleanly || webView.CoreWebView2 == null)
        {
            return;
        }

        string bridgeScript = GetCbtBridgeScript();
        await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(bridgeScript);
        Log.Information("Injected native password reveal suppression and LouisVoxExamApp JavaScript bridge for projectCBT.");
    }

    private async Task ApplyAudioSettingsAsync()
    {
        if (webView?.CoreWebView2 == null)
            return;

        try
        {
            bool isMuted = _config.Audio?.MuteAudio == true || (_config.Audio?.VolumePercent ?? 100) <= 0;
            webView.CoreWebView2.IsMuted = isMuted;

            int volPercent = Math.Clamp(_config.Audio?.VolumePercent ?? 100, 0, 100);
            double volumeRatio = volPercent / 100.0;
            string volStr = volumeRatio.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            string mutedStr = isMuted ? "true" : "false";

            string audioScript = $@"
(function() {{
    const targetVolume = {volStr};
    const isMuted = {mutedStr};

    function enforceVolume(el) {{
        try {{
            if (el) {{
                el.volume = targetVolume;
                el.muted = isMuted;
            }}
        }} catch(e) {{}}
    }}

    const origPlay = HTMLMediaElement.prototype.play;
    HTMLMediaElement.prototype.play = function() {{
        enforceVolume(this);
        return origPlay.apply(this, arguments);
    }};

    document.addEventListener('play', function(e) {{
        if (e.target && e.target instanceof HTMLMediaElement) {{
            enforceVolume(e.target);
        }}
    }}, true);

    function applyAllMedia() {{
        const allMedia = document.querySelectorAll('audio, video');
        for (let i = 0; i < allMedia.length; i++) {{
            enforceVolume(allMedia[i]);
        }}
    }}

    if (document.readyState === 'loading') {{
        document.addEventListener('DOMContentLoaded', applyAllMedia);
    }} else {{
        applyAllMedia();
    }}
}})();";

            await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(audioScript);
            Log.Information("Applied CBT audio configuration: Muted={IsMuted}, Volume={VolumePercent}%", isMuted, volPercent);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to apply CBT audio settings to WebView2");
        }
    }

    private void ConfigureWebViewSettings()
    {
        var settings = webView.CoreWebView2.Settings;

        settings.AreDevToolsEnabled = _isDevSafe;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsPinchZoomEnabled = false;
        settings.IsBuiltInErrorPageEnabled = false;
        settings.IsSwipeNavigationEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;

        try
        {
            string suffix = Constants.UserAgentSuffix.Trim();
            string currentUa = settings.UserAgent;
            string baseUa = string.IsNullOrWhiteSpace(currentUa)
                ? "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36 Edg/120.0.0.0"
                : currentUa;

            if (!baseUa.Contains("ExamBrowser", StringComparison.OrdinalIgnoreCase))
            {
                settings.UserAgent = $"{baseUa} {suffix}";
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to customize UserAgent in settings");
        }
    }

    private void AttachWebViewEvents()
    {
        var core = webView.CoreWebView2;

        core.ContainsFullScreenElementChanged += OnContainsFullScreenElementChanged;
        core.ServerCertificateErrorDetected += OnServerCertificateErrorDetected;
        core.NavigationStarting += OnNavigationStarting;
        core.FrameNavigationStarting += OnFrameNavigationStarting;
        core.NewWindowRequested += OnNewWindowRequested;
        core.DownloadStarting += OnDownloadStarting;
        core.PermissionRequested += OnPermissionRequested;
        core.ProcessFailed += OnProcessFailed;
        core.WebMessageReceived += OnWebMessageReceived;
        core.NavigationCompleted += OnNavigationCompleted;
        core.WindowCloseRequested += OnWindowCloseRequested;
        webView.ZoomFactorChanged += OnWebViewZoomFactorChanged;
    }

    private void OnWindowCloseRequested(object? sender, object e)
    {
        Log.Information("CoreWebView2.WindowCloseRequested intercepted; preventing automatic window closure on submit.");
        RunOnUiThread(() =>
        {
            _overlayTracker.OnWindowCloseRequested();
            ApplyOverlayTrackerToViews();
        });
    }

    private void OnContainsFullScreenElementChanged(object? sender, object e)
    {
        RunOnUiThread(() =>
        {
            if (Mouse.Captured != null)
            {
                Mouse.Capture(null);
            }
        });
    }

    private void OnServerCertificateErrorDetected(object? sender, CoreWebView2ServerCertificateErrorDetectedEventArgs e)
    {
        Log.Warning("Server certificate warning automatically bypassed on {Uri} ({Status})", e.RequestUri, e.ErrorStatus);
        e.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
    }

    // WebView2 Event Handlers

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        string uri = e.Uri;

        // Allow internal about:blank or data-error rendering
        if (uri.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Update tracker when leaving exit URL (deferred until OnNavigationCompleted for showing completion,
        // preventing stuck dark overlays when a reopened finished session immediately HTTP-302 redirects).
        _overlayTracker.OnNavigationStarting(uri, _config.Navigation.ExitUrlPattern);
        if (!_overlayTracker.CompletionVisible && completionOverlay.IsShowing)
        {
            RunOnUiThread(ApplyOverlayTrackerToViews);
        }

        // 1. Check Exit URL
        if (UrlMatcher.MatchesExitUrl(uri, _config.Navigation.ExitUrlPattern))
        {
            Log.Information("Exam exit URL reached: {Uri}", uri);
            _viewModel.UpdateUrl(uri);
            return;
        }

        // 2. Validate URL against whitelist / blacklist / blocked schemes
        if (!UrlMatcher.IsUrlAllowed(uri, _config.Navigation.AllowedUrlPatterns, _config.Navigation.BlockedUrlPatterns))
        {
            Log.Warning("Navigation to blocked or unwhitelisted URL intercepted: {Uri}", uri);
            e.Cancel = true;
            _violationManager?.RecordViolation(ViolationEventType.BlockedUrl, uri);
            ShowErrorPage();
            return;
        }

        _lastValidUrl = uri;
        _viewModel.UpdateUrl(uri);
    }

    private void OnFrameNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        string uri = e.Uri;
        if (uri.Equals("about:blank", StringComparison.OrdinalIgnoreCase)) return;

        if (!UrlMatcher.IsUrlAllowed(uri, _config.Navigation.AllowedUrlPatterns, _config.Navigation.BlockedUrlPatterns))
        {
            Log.Warning("Frame navigation blocked: {Uri}", uri);
            e.Cancel = true;
        }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true; // Prevent external popup windows

        string uri = e.Uri;
        Log.Information("New window requested for {Uri}. Redirecting in same frame.", uri);

        if (UrlMatcher.IsUrlAllowed(uri, _config.Navigation.AllowedUrlPatterns, _config.Navigation.BlockedUrlPatterns))
        {
            webView.CoreWebView2.Navigate(uri);
        }
        else
        {
            _violationManager?.RecordViolation(ViolationEventType.BlockedUrl, uri);
        }
    }

    private void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        if (!_config.Navigation.AllowDownloads)
        {
            Log.Warning("File download blocked: {Uri}", e.DownloadOperation.Uri);
            e.Cancel = true;
        }
    }

    private void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e)
    {
        bool allowed = e.PermissionKind switch
        {
            CoreWebView2PermissionKind.Camera => _config.Permissions.AllowCamera,
            CoreWebView2PermissionKind.Microphone => _config.Permissions.AllowMicrophone,
            CoreWebView2PermissionKind.Geolocation => _config.Permissions.AllowGeolocation,
            CoreWebView2PermissionKind.Notifications => _config.Permissions.AllowNotifications,
            _ => true
        };

        e.State = allowed ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
        Log.Information("Permission request for {Kind} set to {State}", e.PermissionKind, e.State);
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        Log.Error("WebView2 process failed: {Kind}, Reason: {Reason}", e.ProcessFailedKind, e.Reason);
        try
        {
            // Recover back to last good URL or start URL
            string recoverUrl = !string.IsNullOrEmpty(_lastValidUrl) ? _lastValidUrl : _resolvedStartUrl;
            webView.CoreWebView2.Navigate(recoverUrl);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to recover from WebView2 process crash");
            ShowErrorPage();
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            string msg = e.TryGetWebMessageAsString();
            if (string.IsNullOrEmpty(msg)) return;

            if (msg.Equals("retry", StringComparison.OrdinalIgnoreCase))
            {
                Log.Information("User requested retry from error page");
                string target = !string.IsNullOrEmpty(_lastValidUrl) ? _lastValidUrl : _resolvedStartUrl;
                webView.CoreWebView2.Navigate(target);
                return;
            }

            // Handle projectCBT JSON messages from LouisVoxExamApp bridge
            if (msg.StartsWith("{") && msg.EndsWith("}"))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(msg);
                var root = doc.RootElement;
                if (root.TryGetProperty("handler", out var handlerProp))
                {
                    string handler = handlerProp.GetString() ?? "";
                    switch (handler)
                    {
                        case "CBT_CONFIG":
                            int maxStrikes = root.TryGetProperty("maxStrikes", out var ms) ? ms.GetInt32() : 3;
                            int strikes = root.TryGetProperty("strikes", out var s) ? s.GetInt32() : 0;
                            bool isLocked = root.TryGetProperty("isLocked", out var l) && l.GetBoolean();
                            Log.Information("projectCBT Config Synced: maxStrikes={Max}, currentStrikes={Strikes}, locked={Locked}", maxStrikes, strikes, isLocked);
                            RunOnUiThread(() =>
                            {
                                _overlayTracker.OnCbtConfigReceived(isLocked);
                                if (isLocked)
                                {
                                    lockScreen.ShowLock("Sesi ujian berstatus terkunci di server CBT.");
                                }
                                ApplyOverlayTrackerToViews();
                            });
                            break;

                        case "CBT_VIOLATION":
                            string vType = root.TryGetProperty("type", out var vt) ? vt.GetString() ?? "" : "";
                            string vMsg = root.TryGetProperty("message", out var vm) ? vm.GetString() ?? "" : "Pelanggaran ujian terdeteksi.";
                            int vStrikes = root.TryGetProperty("strikes", out var vs) ? vs.GetInt32() : 1;
                            bool vLocked = root.TryGetProperty("isLocked", out var vl) && vl.GetBoolean();
                            Log.Warning("projectCBT Violation Event: Type={Type}, Message={Msg}, Strikes={Strikes}, Locked={Locked}", vType, vMsg, vStrikes, vLocked);
                            RunOnUiThread(() =>
                            {
                                if (vLocked)
                                {
                                    ShowLockOverlay(vMsg);
                                }
                                else
                                {
                                    ShowWarningOverlay(vMsg, vStrikes);
                                }
                            });
                            break;

                        case "CBT_UNLOCKED":
                            Log.Information("projectCBT Remote Unlock: Proctor unlocked student session via web dashboard.");
                            RunOnUiThread(() =>
                            {
                                lockScreen.RemoteUnlock();
                            });
                            break;

                        case "CBT_FINISHED":
                            Log.Information("projectCBT Finished: Exam submitted successfully. Initiating completion countdown.");
                            RunOnUiThread(() =>
                            {
                                _overlayTracker.OnCbtFinished();
                                ApplyOverlayTrackerToViews();
                            });
                            break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error handling WebMessage from WebView2");
        }
    }

    private void RunOnUiThread(Action action)
    {
        if (_isClosingCleanly || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!_isClosingCleanly && !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                {
                    action();
                }
            });
        }
    }

    private void ShowWarningOverlay(string msg, int count)
    {
        if (_overlayTracker.LockVisible || _overlayTracker.CompletionVisible)
        {
            return;
        }

        _overlayTracker.SetWarningVisible(true);
        warningOverlay.ShowWarning(msg, count);
        SyncWebOverlayActive();
    }

    private void ShowLockOverlay(string reason)
    {
        _overlayTracker.SetLockVisible(true);
        warningOverlay.HideWithoutNotify();
        lockScreen.ShowLock(reason);
        SyncWebOverlayActive();
    }

    private void ApplyOverlayTrackerToViews()
    {
        if (_overlayTracker.CompletionVisible)
        {
            warningOverlay.HideWithoutNotify();
            if (!completionOverlay.IsShowing)
            {
                completionOverlay.ShowCompletion(_config.Navigation.ExitUrlAutoCloseSeconds);
            }
        }
        else if (completionOverlay.IsShowing)
        {
            completionOverlay.HideCompletion();
        }

        SyncWebOverlayActive();
    }

    private void OnWarningOverlayDismissed()
    {
        _overlayTracker.SetWarningVisible(false);
        SyncWebOverlayActive();
    }

    private void SyncWebOverlayActive()
    {
        bool isOverlayActive = _overlayTracker.IsWebOverlayActive;
        RunOnUiThread(() =>
        {
            if (webView != null)
            {
                // Disable WebView2 hit-testing and keyboard Tab entry while an opaque overlay or ExitDialog is active,
                // without ever altering topToolbar.IsEnabled, topToolbar.Visibility, or webView.Visibility.
                webView.IsEnabled = !isOverlayActive;
            }
            SetWebOverlayActive(isOverlayActive);
        });
    }

    private void ExecuteWebScriptSafe(string js)
    {
        if (_isClosingCleanly) return;

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ExecuteWebScriptSafe(js));
            return;
        }

        try
        {
            if (_isClosingCleanly || webView?.CoreWebView2 == null)
            {
                return;
            }

            _ = webView.CoreWebView2.ExecuteScriptAsync(js);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "ExecuteScriptAsync skipped or failed");
        }
    }

    private void SetWebOverlayActive(bool active)
    {
        string js = active
            ? "window.__exambro_overlay_active = true; window.__louisvox_suppress_blur = true;"
            : "window.__exambro_overlay_active = false; window.__louisvox_suppress_blur = false;";
        ExecuteWebScriptSafe(js);
    }

    private void SetWebNetworkTolerance(bool active)
    {
        string js = active
            ? "window.__louisvox_network_unstable = true; window.__louisvox_suppress_blur = true; window.__cbt_last_unstable_time = Date.now();"
            : "window.__louisvox_network_unstable = false;";
        ExecuteWebScriptSafe(js);
    }

    private static void CleanupStaleWebView2Locks(string dataFolder)
    {
        if (string.IsNullOrWhiteSpace(dataFolder) || !Directory.Exists(dataFolder))
            return;

        string[] lockRelativePaths =
        {
            "SingletonLock",
            "SingletonCookie",
            "SingletonSocket",
            "lockfile",
            Path.Combine("Default", "LOCK"),
            Path.Combine("Default", "Session Storage", "LOCK"),
            Path.Combine("Default", "Shared Proto DB", "LOCK"),
            Path.Combine("Default", "Local Storage", "leveldb", "LOCK")
        };

        foreach (string relPath in lockRelativePaths)
        {
            try
            {
                string fullPath = Path.Combine(dataFolder, relPath);
                if (File.Exists(fullPath))
                {
                    File.SetAttributes(fullPath, FileAttributes.Normal);
                    File.Delete(fullPath);
                }
            }
            catch { }
        }
    }

    private void NotifyWebAntiCheatViolation(string type, string reason)
    {
        string typeJson = System.Text.Json.JsonSerializer.Serialize(type ?? string.Empty);
        string reasonJson = System.Text.Json.JsonSerializer.Serialize(reason ?? string.Empty);
        string js = $"if (typeof window.__cbtReportViolation === 'function') {{ window.__cbtReportViolation({typeJson}, {{ reason: {reasonJson} }}); }}";
        ExecuteWebScriptSafe(js);
    }

    private void NotifyWebAntiCheatSevereViolation(string reason)
    {
        string reasonJson = System.Text.Json.JsonSerializer.Serialize(reason ?? string.Empty);
        string js = $"if (typeof window.__cbtReportSevereViolation === 'function') {{ window.__cbtReportSevereViolation({reasonJson}); }}";
        ExecuteWebScriptSafe(js);
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        _viewModel.CanGoBack = _config.Navigation.AllowBackForward && webView.CanGoBack;
        _viewModel.CanGoForward = _config.Navigation.AllowBackForward && webView.CanGoForward;

        string? resolvedUri = webView.Source?.ToString();
        if (e.IsSuccess && !string.IsNullOrWhiteSpace(resolvedUri))
        {
            pnlWebViewInitError.Visibility = Visibility.Collapsed;
            _viewModel.UpdateUrl(resolvedUri);
        }

        _overlayTracker.OnNavigationCompleted(resolvedUri, e.IsSuccess, _config.Navigation.ExitUrlPattern);
        ApplyOverlayTrackerToViews();

        if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled
            && e.WebErrorStatus != CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect
            && e.WebErrorStatus != CoreWebView2WebErrorStatus.CertificateExpired
            && e.WebErrorStatus != CoreWebView2WebErrorStatus.CertificateRevoked
            && e.WebErrorStatus != CoreWebView2WebErrorStatus.CertificateIsInvalid)
        {
            Log.Warning("Navigation completed with failure status: {Status}", e.WebErrorStatus);

            // Toleransi tinggi: Jika siswa berada dalam lembar ujian (/exam/workspace),
            // jangan hapus DOM lembar soal dengan ErrorPage saat koneksi bermasalah sementara!
            string currentUrl = webView.Source?.ToString() ?? _lastValidUrl;
            if (_viewModel.PingService.TolerancePolicy.ShouldPreventErrorPageNavigation(currentUrl))
            {
                Log.Warning("Suppressing ErrorPage navigation during transient network drop/instability to protect exam workspace.");
                SetWebNetworkTolerance(true);
                return;
            }

            ShowErrorPage();
        }
    }

    private void ShowErrorPage()
    {
        try
        {
            if (webView?.CoreWebView2 != null)
            {
                string html = GetErrorPageHtml();
                webView.NavigateToString(html);
            }
            else
            {
                pnlWebViewInitError.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to render error page");
            pnlWebViewInitError.Visibility = Visibility.Visible;
        }
    }

    private void BtnInitErrorExit_Click(object sender, RoutedEventArgs e)
    {
        ShowExitConfirmation();
    }

    private static string GetErrorPageHtml()
    {
        try
        {
            var assembly = typeof(ExamWindow).Assembly;
            using var stream = assembly.GetManifestResourceStream("ExamBro.Exam.Resources.ErrorPage.html");
            if (stream != null)
            {
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Embedded ErrorPage.html resource read failure");
        }

        return "<html><body style='font-family:sans-serif;text-align:center;padding:50px;'>" +
               "<h2>Halaman Tidak Dapat Dimuat</h2><p>Terjadi kendala pada koneksi ujian.</p>" +
               "<button onclick=\"window.chrome.webview.postMessage('retry')\">Coba Lagi</button></body></html>";
    }

    protected override void OnPreviewMouseUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseUp(e);
        if (Mouse.Captured != null)
        {
            Mouse.Capture(null);
        }
    }

    private void Toolbar_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (Mouse.Captured != null)
        {
            Mouse.Capture(null);
        }
    }

    private void Toolbar_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Mouse.Captured != null)
        {
            Mouse.Capture(null);
        }
    }

    // Navigation Command Callbacks

    private void OnGoBackRequested()
    {
        if (Mouse.Captured != null) Mouse.Capture(null);
        if (_config.Navigation.AllowBackForward && webView.CanGoBack)
        {
            webView.GoBack();
        }
    }

    private void OnGoForwardRequested()
    {
        if (Mouse.Captured != null) Mouse.Capture(null);
        if (_config.Navigation.AllowBackForward && webView.CanGoForward)
        {
            webView.GoForward();
        }
    }

    private void OnReloadRequested()
    {
        if (Mouse.Captured != null) Mouse.Capture(null);
        if (_config.Navigation.AllowReload && webView.CoreWebView2 != null)
        {
            string? recoveryTarget = ExamOverlayStateTracker.ResolveReloadTarget(
                webView.Source?.AbsoluteUri,
                _lastValidUrl,
                _resolvedStartUrl);

            if (recoveryTarget != null)
            {
                webView.CoreWebView2.Navigate(recoveryTarget);
            }
            else
            {
                webView.Reload();
            }
        }
    }

    private void OnGoHomeRequested()
    {
        if (Mouse.Captured != null) Mouse.Capture(null);
        webView.CoreWebView2?.Navigate(_resolvedStartUrl);
    }

    private void OnZoomFactorChangeRequested(double zoom)
    {
        RunOnUiThread(() =>
        {
            if (webView.CoreWebView2 != null)
            {
                webView.ZoomFactor = zoom;
            }
        });
    }

    private void OnWebViewZoomFactorChanged(object? sender, EventArgs e)
    {
        double current = webView.ZoomFactor;
        if (current < 0.50 || current > 1.50)
        {
            double clamped = Math.Clamp(current, 0.50, 1.50);
            webView.ZoomFactor = clamped;
            _viewModel.SetZoom(clamped);
        }
        else
        {
            _viewModel.SetZoom(current);
        }
    }

    private void OnWindowPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Lock scroll zoom: suppress wheel when Ctrl is pressed
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            e.Handled = true;
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Multi-layer defense: suppress F10 and all Function keys (F1-F24) in WPF
        Key realKey = e.Key == Key.System ? e.SystemKey : e.Key;
        if (realKey == Key.F10 || (realKey >= Key.F1 && realKey <= Key.F24 && realKey != Key.F4 && (!_config.Security.AllowRefresh || realKey != Key.F5)))
        {
            e.Handled = true;
            return;
        }

        // Multi-layer defense: silently block copy/paste shortcuts when AllowCopyPaste is false
        if (!_config.Security.AllowCopyPaste)
        {
            bool isCtrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            bool isShift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

            if (isCtrl && (e.Key == Key.C || e.Key == Key.V || e.Key == Key.X || e.Key == Key.Insert))
            {
                e.Handled = true;
                return;
            }

            if (isShift && e.Key == Key.Insert)
            {
                e.Handled = true;
                return;
            }
        }

        // Keyboard zoom shortcuts (Ctrl+Plus, Ctrl+Minus, Ctrl+0) when no overlay is active.
        if (!_overlayTracker.IsWebOverlayActive &&
            Keyboard.Modifiers.HasFlag(ModifierKeys.Control) &&
            !Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
        {
            bool isShiftHeld = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            ICommand? zoomCommand = realKey switch
            {
                Key.OemPlus or Key.Add => _viewModel.ZoomInCommand,
                Key.OemMinus or Key.Subtract when !isShiftHeld => _viewModel.ZoomOutCommand,
                Key.D0 or Key.NumPad0 when !isShiftHeld => _viewModel.ResetZoomCommand,
                _ => null
            };

            if (zoomCommand != null)
            {
                if (zoomCommand.CanExecute(null))
                {
                    zoomCommand.Execute(null);
                }
                e.Handled = true;
                return;
            }
        }

        // Fallback for dev mode where low-level keyboard hook is not installed
        if (_isDevSafe && (e.Key == Key.Escape || (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && e.Key == Key.B)))
        {
            ShowExitConfirmation();
            e.Handled = true;
        }
    }

    private void OnWindowPreviewKeyUp(object sender, KeyEventArgs e)
    {
        Key realKey = e.Key == Key.System ? e.SystemKey : e.Key;
        if (realKey == Key.F10 || (realKey >= Key.F1 && realKey <= Key.F24 && realKey != Key.F4 && (!_config.Security.AllowRefresh || realKey != Key.F5)))
        {
            e.Handled = true;
            return;
        }

        if (!_config.Security.AllowCopyPaste)
        {
            bool isCtrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            bool isShift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

            if (isCtrl && (e.Key == Key.C || e.Key == Key.V || e.Key == Key.X || e.Key == Key.Insert))
            {
                e.Handled = true;
                return;
            }

            if (isShift && e.Key == Key.Insert)
            {
                e.Handled = true;
            }
        }
    }

    private const int WM_QUERYENDSESSION = 0x0011;
    private const int WM_ENDSESSION = 0x0016;
    private const int WM_DISPLAYCHANGE = 0x007E;
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_KEYMENU = 0xF100;
    private const int WM_APPCOMMAND = 0x0319;
    private const int WM_KEYDOWN_MSG = 0x0100;
    private const int WM_KEYUP_MSG = 0x0101;
    private const int WM_SYSKEYDOWN_MSG = 0x0104;
    private const int WM_SYSKEYUP_MSG = 0x0105;

    private void OnApplicationSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        // Do NOT disengage kiosk here: WPF raises SessionEnding during WM_QUERYENDSESSION, which can still be canceled.
        // Actual disengagement happens only when WM_ENDSESSION confirms wParam != 0.
        Log.Information("Windows SessionEnding query received ({Reason}). Waiting for confirmed WM_ENDSESSION.", e.ReasonSessionEnding);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // 0. Allow Windows shutdown/restart/logoff query, but disengage kiosk ONLY on confirmed WM_ENDSESSION (wParam != 0)
        if (msg == WM_QUERYENDSESSION)
        {
            handled = true;
            return (IntPtr)1;
        }
        if (msg == WM_ENDSESSION)
        {
            if (wParam != IntPtr.Zero)
            {
                _isClosingCleanly = true;
                _focusGuard?.SetSuspended(true);
                _keyboardHook?.SetSuspended(true);
                try { _kioskLock?.Disengage(); } catch { }
            }
            return IntPtr.Zero;
        }

        // 0b. Re-evaluate monitor policy when display topology changes mid-exam (e.g. second monitor hotplugged)
        if (msg == WM_DISPLAYCHANGE && !_isDevSafe && !_isClosingCleanly)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_isClosingCleanly) return;
                _screenProtection?.EnforceMonitorPolicy(msgText =>
                {
                    _violationManager?.RecordViolation(ViolationEventType.MultiMonitor, msgText);
                    NotifyWebAntiCheatViolation("multi_monitor", msgText);
                });
            });
        }

        // 1. Block SC_KEYMENU (system menu / menu bar activation from F10 or Alt)
        if (msg == WM_SYSCOMMAND)
        {
            int command = wParam.ToInt32() & 0xFFF0;
            if (command == SC_KEYMENU)
            {
                handled = true;
                return IntPtr.Zero;
            }
        }

        // 2. Block F10 and Function keys (F1-F24) directly at window message level
        if (msg == WM_KEYDOWN_MSG || msg == WM_KEYUP_MSG || msg == WM_SYSKEYDOWN_MSG || msg == WM_SYSKEYUP_MSG)
        {
            int vk = wParam.ToInt32();
            if (vk == 0x79 || (vk >= 0x70 && vk <= 0x87 && vk != 0x73 && (!_config.Security.AllowRefresh || vk != 0x74)))
            {
                handled = true;
                return IntPtr.Zero;
            }
        }

        // 2b. Block copy / paste shortcuts (Ctrl+C, Ctrl+V, Ctrl+X, Ctrl+Insert, Shift+Insert) at window message level
        if (!_config.Security.AllowCopyPaste && (msg == WM_KEYDOWN_MSG || msg == WM_KEYUP_MSG))
        {
            int vk = wParam.ToInt32();
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

            if (ctrl && (vk == 0x43 || vk == 0x56 || vk == 0x58 || vk == 0x2D)) // C, V, X, Insert
            {
                handled = true;
                return IntPtr.Zero;
            }

            if (shift && vk == 0x2D) // Shift + Insert
            {
                handled = true;
                return IntPtr.Zero;
            }
        }

        // 3. Block multimedia and app commands (e.g. mic mute, camera toggle, media keys)
        if (msg == WM_APPCOMMAND)
        {
            handled = true;
            return (IntPtr)1;
        }

        return IntPtr.Zero;
    }

    // Proctor Exit & Lock Screen Handling

    private bool _isExitDialogOpen;

    private void ShowExitConfirmation()
    {
        if (_isExitDialogOpen) return;
        _isExitDialogOpen = true;
        _overlayTracker.SetExitDialogOpen(true);

        if (Mouse.Captured != null) Mouse.Capture(null);
        _focusGuard?.SetSuspended(true);
        _keyboardHook?.SetSuspended(true);
        SyncWebOverlayActive();
        try
        {
            var dialog = new ExitDialog(_config, _exitAttemptTracker)
            {
                Owner = this,
                Topmost = true
            };

            if (dialog.ShowDialog() == true)
            {
                Log.Information("Authorized proctor exit initiated");
                CloseGracefully();
            }
        }
        finally
        {
            _isExitDialogOpen = false;
            _overlayTracker.SetExitDialogOpen(false);
            if (Mouse.Captured != null) Mouse.Capture(null);
            if (!_isClosingCleanly)
            {
                SyncWebOverlayActive();
                _keyboardHook?.SetSuspended(false);
                _focusGuard?.SetSuspended(false);
                _focusGuard?.ReclaimFocus();
            }
        }
    }

    private void OnLockScreenUnlocked()
    {
        _overlayTracker.SetLockVisible(false);
        SyncWebOverlayActive();
        _violationManager?.ResetCount(ViolationEventType.FocusLost);
        _violationManager?.ResetCount(ViolationEventType.BlockedKey);
        _violationManager?.ResetCount(ViolationEventType.BlockedProcess);
        _focusGuard?.ReclaimFocus();
    }

    public void CloseGracefully()
    {
        _isClosingCleanly = true;
        Close();
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_isClosingCleanly)
        {
            e.Cancel = true;
            ShowExitConfirmation();
            return;
        }

        Log.Information("Closing ExamWindow and tearing down security services...");

        // Defensively teardown all services
        try
        {
            if (Application.Current != null)
            {
                Application.Current.SessionEnding -= OnApplicationSessionEnding;
            }
        }
        catch { }
        try { HwndSource.FromHwnd(_hwnd)?.RemoveHook(WndProc); } catch { }
        try { _focusGuard?.Dispose(); } catch (Exception ex) { Log.Error(ex, "FocusGuard disposal error"); }
        try { _keyboardHook?.Dispose(); } catch (Exception ex) { Log.Error(ex, "KeyboardHook disposal error"); }
        try { _processMonitor?.Dispose(); } catch (Exception ex) { Log.Error(ex, "ProcessMonitor disposal error"); }
        try { _clipboardService?.Dispose(); } catch (Exception ex) { Log.Error(ex, "ClipboardService disposal error"); }
        try { _screenProtection?.Dispose(); } catch (Exception ex) { Log.Error(ex, "ScreenProtection disposal error"); }
        try { _kioskLock?.Dispose(); } catch (Exception ex) { Log.Error(ex, "KioskLock disposal error"); }
        try { _viewModel.PingService.PingUpdated -= OnPingStatusChanged; } catch { }
        try { _viewModel.Dispose(); } catch (Exception ex) { Log.Error(ex, "ViewModel disposal error"); }

        // Clear browsing data on exit
        try
        {
            webView.CoreWebView2?.Profile?.ClearBrowsingDataAsync();
        }
        catch
        {
            // best effort
        }

        // Unhook CoreWebView2 and dispose WebView2 to terminate browser engine threads and child renderers
        try
        {
            if (webView.CoreWebView2 != null)
            {
                var core = webView.CoreWebView2;
                core.ContainsFullScreenElementChanged -= OnContainsFullScreenElementChanged;
                core.ServerCertificateErrorDetected -= OnServerCertificateErrorDetected;
                core.NavigationStarting -= OnNavigationStarting;
                core.FrameNavigationStarting -= OnFrameNavigationStarting;
                core.NewWindowRequested -= OnNewWindowRequested;
                core.DownloadStarting -= OnDownloadStarting;
                core.PermissionRequested -= OnPermissionRequested;
                core.ProcessFailed -= OnProcessFailed;
                core.WebMessageReceived -= OnWebMessageReceived;
                core.NavigationCompleted -= OnNavigationCompleted;
                core.WindowCloseRequested -= OnWindowCloseRequested;
            }
            webView.ZoomFactorChanged -= OnWebViewZoomFactorChanged;
            webView.Stop();
            webView.Dispose();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "WebView2 disposal error");
        }

        // Terminate any leftover ExamBro.Config sibling processes
        ProcessMonitorService.TerminateSiblingExamBroProcesses();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        ProcessMonitorService.TerminateSiblingExamBroProcesses();
        Application.Current?.Shutdown(0);
    }
}
