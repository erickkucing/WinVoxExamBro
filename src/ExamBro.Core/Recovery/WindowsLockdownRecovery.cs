using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Serilog;

namespace ExamBro.Core.Recovery;

/// <summary>
/// Shared, idempotent Windows kiosk lockdown detection, cleanup, Run/RunOnce/Task registration cleanup,
/// and shell policy refresh (<c>WM_SETTINGCHANGE</c> + <c>StartMenuExperienceHost</c>) used by both
/// <c>ExamBro.Exam</c> and <c>ExamBro.Config</c>.
/// </summary>
public static class WindowsLockdownRecovery
{
    private static readonly ILogger Log = Serilog.Log.ForContext(typeof(WindowsLockdownRecovery));

    public static readonly string[] SystemPolicyValueNames =
    {
        "DisableTaskMgr",
        "DisableLockWorkstation",
        "DisableChangePassword",
        "HideFastUserSwitching",
        "NoDispCPL"
    };

    public static readonly string[] ExplorerPolicyValueNames =
    {
        "NoLogoff",
        "NoClose",
        "DisableNotificationCenter",
        "DisableNotificationCenterIcon",
        "HideNotificationCenterIcon",
        "DisableControlCenter",
        "HideControlCenter",
        "DisableQuickSettings",
        "NoControlCenter",
        "NoWindowsInkWorkspace",
        "NoWinKeys"
    };

    public static readonly string[] GroupPolicyExplorerValueNames =
    {
        "DisableNotificationCenter",
        "DisableNotificationCenterIcon",
        "HideNotificationCenterIcon",
        "DisableControlCenter",
        "HideControlCenter",
        "DisableQuickSettings",
        "NoControlCenter",
        "NoWinKeys"
    };

    private const int SW_SHOW = 5;
    private const uint WM_SETTINGCHANGE = 0x001A;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private static readonly IntPtr HwndBroadcast = new(0xFFFF);

    private const uint SPI_SETSTICKYKEYS = 0x003B;
    private const uint SPI_SETFILTERKEYS = 0x0033;
    private const uint SPI_SETTOGGLEKEYS = 0x0035;
    private const uint SPIF_SENDCHANGE = 0x0002;

    private const uint SKF_HOTKEYACTIVE = 0x00000004;
    private const uint SKF_CONFIRMHOTKEY = 0x00000008;
    private const uint FKF_HOTKEYACTIVE = 0x00000004;
    private const uint FKF_CONFIRMHOTKEY = 0x00000008;
    private const uint TKF_HOTKEYACTIVE = 0x00000004;
    private const uint TKF_CONFIRMHOTKEY = 0x00000008;

    [StructLayout(LayoutKind.Sequential)]
    private struct STICKYKEYS
    {
        public uint cbSize;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILTERKEYS
    {
        public uint cbSize;
        public uint dwFlags;
        public uint iWaitMSec;
        public uint iDelayMSec;
        public uint iRepeatMSec;
        public uint iBounceMSec;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOGGLEKEYS
    {
        public uint cbSize;
        public uint dwFlags;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint msg,
        IntPtr wParam,
        string lParam,
        uint fuFlags,
        uint uTimeout,
        out IntPtr lpdwResult);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(
        uint uiAction,
        uint uiParam,
        ref STICKYKEYS pvParam,
        uint fWinIni);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(
        uint uiAction,
        uint uiParam,
        ref FILTERKEYS pvParam,
        uint fWinIni);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(
        uint uiAction,
        uint uiParam,
        ref TOGGLEKEYS pvParam,
        uint fWinIni);

    /// <summary>
    /// Returns true if an active student browser process (<c>ExamBro.Exam</c> or <c>LouisVox ExamBro</c>)
    /// is currently running (excluding the calling process).
    /// </summary>
    public static bool IsExamProcessRunning()
    {
        int selfPid = Environment.ProcessId;
        foreach (string procName in new[] { "ExamBro.Exam", "LouisVox ExamBro" })
        {
            try
            {
                var procs = Process.GetProcessesByName(procName);
                try
                {
                    foreach (var p in procs)
                    {
                        if (p.Id != selfPid)
                        {
                            return true;
                        }
                    }
                }
                finally
                {
                    foreach (var p in procs)
                    {
                        p.Dispose();
                    }
                }
            }
            catch
            {
                // Best effort process query
            }
        }

        return false;
    }

    /// <summary>
    /// Checks whether the system has recovery journal/script files, residual Run/RunOnce hooks,
    /// or active lockdown policies (<c>NoClose</c>, <c>NoLogoff</c>, <c>DisableTaskMgr</c>, IFEO).
    /// </summary>
    public static bool HasResidualLockdownState()
    {
        if (RecoveryState.NeedsRecovery() ||
            File.Exists(Constants.SystemRecoveryCmdPath) ||
            File.Exists(Constants.UserRecoveryCmdPath))
        {
            return true;
        }

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            foreach (bool useHklm in new[] { false, true })
            {
                if (GetRegistryValue(Constants.ExplorerPolicySubKey, "NoClose", useHklm) == 1 ||
                    GetRegistryValue(Constants.ExplorerPolicySubKey, "NoLogoff", useHklm) == 1 ||
                    GetRegistryValue(Constants.SystemPolicySubKey, "DisableTaskMgr", useHklm) == 1)
                {
                    return true;
                }
            }

            if (HasRegistryValue(Constants.RunSubKey, Constants.UserRunValueName, useHklm: false) ||
                HasRegistryValue(Constants.RunOnceSubKey, Constants.MachineRunOnceValueName, useHklm: true) ||
                HasRegistryValue(Constants.RunOnceSubKey, Constants.MachineRunOnceAltValueName, useHklm: true))
            {
                return true;
            }

            using var ifeoKey = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\DisplaySwitch.exe");
            string? debugger = ifeoKey?.GetValue("Debugger")?.ToString();
            if (!string.IsNullOrEmpty(debugger) &&
                debugger.Contains("systray.exe", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Error checking for residual lockdown registry keys");
        }

        return false;
    }

    /// <summary>
    /// Shows the primary and secondary Windows taskbars if present.
    /// </summary>
    public static void ShowTaskbar()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            IntPtr primaryTray = FindWindow("Shell_TrayWnd", null);
            if (primaryTray != IntPtr.Zero)
            {
                ShowWindow(primaryTray, SW_SHOW);
            }

            IntPtr secondaryTray = FindWindow("Shell_SecondaryTrayWnd", null);
            if (secondaryTray != IntPtr.Zero)
            {
                ShowWindow(secondaryTray, SW_SHOW);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to restore taskbar");
        }
    }

    /// <summary>
    /// Notifies Explorer and Win32 shell components that policy keys changed (<c>WM_SETTINGCHANGE</c> "Policy")
    /// and optionally restarts <c>StartMenuExperienceHost</c> so Power/Shutdown options refresh immediately.
    /// </summary>
    public static void BroadcastPolicyAndRefreshShell(bool restartStartMenuHost = true)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            SendMessageTimeout(HwndBroadcast, WM_SETTINGCHANGE, IntPtr.Zero, "Policy", SMTO_ABORTIFHUNG, 1000, out _);
            SendMessageTimeout(HwndBroadcast, WM_SETTINGCHANGE, new IntPtr(1), "Policy", SMTO_ABORTIFHUNG, 1000, out _);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed broadcasting WM_SETTINGCHANGE Policy");
        }

        ShowTaskbar();

        if (!restartStartMenuHost)
        {
            return;
        }

        try
        {
            var procs = Process.GetProcessesByName("StartMenuExperienceHost");
            try
            {
                foreach (var p in procs)
                {
                    try { p.Kill(); } catch { }
                }
            }
            finally
            {
                foreach (var p in procs)
                {
                    p.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed refreshing StartMenuExperienceHost");
        }
    }

    /// <summary>
    /// Removes recovery entries from <c>HKCU\...\Run</c>, <c>HKLM\...\RunOnce</c> (with physical flush),
    /// and unregisters both SYSTEM and per-user recovery Scheduled Tasks.
    /// </summary>
    public static void UnregisterRecoveryHooksAndTasks()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        DeleteRegistryValue(Constants.RunSubKey, Constants.UserRunValueName, useHklm: false, flushKey: true);
        DeleteRegistryValue(Constants.RunOnceSubKey, Constants.MachineRunOnceValueName, useHklm: true, flushKey: true);
        DeleteRegistryValue(Constants.RunOnceSubKey, Constants.MachineRunOnceAltValueName, useHklm: true, flushKey: true);

        TryRunSchtasks($"/Delete /TN \"{Constants.RecoveryScheduledTaskName}\" /F", 5000, out _, out _);
        TryRunSchtasks($"/Delete /TN \"{Constants.UserRecoveryScheduledTaskName}\" /F", 5000, out _, out _);
    }

    /// <summary>
    /// Executes <c>schtasks.exe</c> safely without ever reading <see cref="Process.ExitCode"/>
    /// before <see cref="Process.WaitForExit(int)"/> confirms termination.
    /// </summary>
    public static bool TryRunSchtasks(string arguments, int timeoutMs, out int exitCode, out string output)
    {
        exitCode = -1;
        output = string.Empty;

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };

            if (!proc.Start())
            {
                return false;
            }

            Task<string> stdOutTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> stdErrTask = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(timeoutMs))
            {
                Log.Warning("schtasks.exe timed out after {TimeoutMs}ms for args: {Args}", timeoutMs, arguments);
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }

            exitCode = proc.ExitCode;
            string stdout = stdOutTask.Wait(500) ? stdOutTask.Result : string.Empty;
            string stderr = stdErrTask.Wait(500) ? stdErrTask.Result : string.Empty;
            output = $"{stdout}\n{stderr}".Trim();
            return exitCode == 0;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "schtasks.exe execution failed for args: {Args}", arguments);
            return false;
        }
    }

    /// <summary>
    /// Restores Windows state after an ungraceful shutdown, crash, or hard power-off.
    /// Safe to run elevated (Admin/SYSTEM) or non-elevated (Standard User) and across processes.
    /// </summary>
    public static void RestoreFromRecovery(ILogger? logger = null)
    {
        var log = logger ?? Log;
        log.Information("Performing emergency recovery of system state...");

        try
        {
            var state = RecoveryState.Load();

            ShowTaskbar();

            if (OperatingSystem.IsWindows())
            {
                // Always perform baseline cleanup of all known lockdown policy keys first
                // so that even a partial/interrupted lockdown leaves zero NoClose/NoLogoff keys behind
                foreach (bool useHklm in new[] { false, true })
                {
                    foreach (string name in SystemPolicyValueNames)
                    {
                        DeleteRegistryValue(Constants.SystemPolicySubKey, name, useHklm);
                    }
                    foreach (string name in ExplorerPolicyValueNames)
                    {
                        DeleteRegistryValue(Constants.ExplorerPolicySubKey, name, useHklm);
                    }
                    foreach (string name in GroupPolicyExplorerValueNames)
                    {
                        DeleteRegistryValue(Constants.GroupPolicyExplorerSubKey, name, useHklm);
                    }
                }
                DeleteRegistryValue(@"Control Panel\Desktop", "LowLevelHooksTimeout", useHklm: false);

                if (!string.IsNullOrWhiteSpace(state?.UserSid))
                {
                    CleanupUserSidHivePolicies(state.UserSid);
                }

                // Re-apply any pre-existing non-null original registry values captured before lockdown
                if (state != null && state.OriginalRegistryValues.Count > 0)
                {
                    foreach (var entry in state.OriginalRegistryValues)
                    {
                        try
                        {
                            string fullPath = entry.Key;
                            int? originalValue = entry.Value;
                            bool isHklm = fullPath.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase);
                            string pathWithoutRoot = (isHklm || fullPath.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase))
                                ? fullPath[5..]
                                : fullPath;

                            int lastBackslash = pathWithoutRoot.LastIndexOf('\\');
                            if (lastBackslash <= 0) continue;

                            string subKey = pathWithoutRoot[..lastBackslash];
                            string valueName = pathWithoutRoot[(lastBackslash + 1)..];

                            if (originalValue.HasValue)
                            {
                                SetRegistryValue(subKey, valueName, originalValue.Value, useHklm: isHklm);
                            }
                            else
                            {
                                DeleteRegistryValue(subKey, valueName, useHklm: isHklm);
                            }
                        }
                        catch (Exception ex)
                        {
                            log.Warning(ex, "Recovery: Failed to revert registry key {Key}", entry.Key);
                        }
                    }
                }

                DeleteRegistrySubKeyTree(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\DisplaySwitch.exe", useHklm: true);

                // Re-enable accessibility hotkeys
                try
                {
                    uint skFlags = (state != null && state.OriginalStickyKeysFlags != 0)
                        ? state.OriginalStickyKeysFlags
                        : (SKF_HOTKEYACTIVE | SKF_CONFIRMHOTKEY);
                    var sk = new STICKYKEYS { cbSize = (uint)Marshal.SizeOf<STICKYKEYS>(), dwFlags = skFlags };
                    SystemParametersInfo(SPI_SETSTICKYKEYS, sk.cbSize, ref sk, SPIF_SENDCHANGE);

                    uint fkFlags = (state != null && state.OriginalFilterKeysFlags != 0)
                        ? state.OriginalFilterKeysFlags
                        : (FKF_HOTKEYACTIVE | FKF_CONFIRMHOTKEY);
                    var fk = new FILTERKEYS { cbSize = (uint)Marshal.SizeOf<FILTERKEYS>(), dwFlags = fkFlags };
                    SystemParametersInfo(SPI_SETFILTERKEYS, fk.cbSize, ref fk, SPIF_SENDCHANGE);

                    uint tkFlags = (state != null && state.OriginalToggleKeysFlags != 0)
                        ? state.OriginalToggleKeysFlags
                        : (TKF_HOTKEYACTIVE | TKF_CONFIRMHOTKEY);
                    var tk = new TOGGLEKEYS { cbSize = (uint)Marshal.SizeOf<TOGGLEKEYS>(), dwFlags = tkFlags };
                    SystemParametersInfo(SPI_SETTOGGLEKEYS, tk.cbSize, ref tk, SPIF_SENDCHANGE);
                }
                catch (Exception ex)
                {
                    log.Warning(ex, "Recovery: Failed to restore accessibility hotkeys");
                }

                // Restart explorer if needed
                var explorerProcs = Process.GetProcessesByName("explorer");
                bool explorerRunning = explorerProcs.Length > 0;
                foreach (var ep in explorerProcs) ep.Dispose();

                if ((state?.ExplorerWasKilled == true || !explorerRunning) && Environment.UserInteractive)
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = "explorer.exe",
                            UseShellExecute = true
                        });
                    }
                    catch (Exception ex)
                    {
                        log.Warning(ex, "Recovery: Failed to restart explorer.exe");
                    }
                }

                RestoreKeyboardFilterStatic(state, log);
            }

            UnregisterRecoveryHooksAndTasks();
            RecoveryState.ClearRecoveryFile();
            BroadcastPolicyAndRefreshShell(restartStartMenuHost: true);
            log.Information("System state successfully restored");
        }
        catch (Exception ex)
        {
            log.Error(ex, "Critical error during RestoreFromRecovery");
        }
    }

    [SupportedOSPlatform("windows")]
    public static int? GetRegistryValue(string subKey, string valueName, bool useHklm = false)
    {
        try
        {
            var baseKey = useHklm ? Registry.LocalMachine : Registry.CurrentUser;
            using var key = baseKey.OpenSubKey(subKey);
            object? val = key?.GetValue(valueName);
            if (val is int intVal) return intVal;
            if (val is not null && int.TryParse(val.ToString(), out int parsed)) return parsed;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Registry read error for {Root}\\{SubKey}\\{ValueName}", useHklm ? "HKLM" : "HKCU", subKey, valueName);
        }
        return null;
    }

    [SupportedOSPlatform("windows")]
    public static bool HasRegistryValue(string subKey, string valueName, bool useHklm = false)
    {
        try
        {
            var baseKey = useHklm ? Registry.LocalMachine : Registry.CurrentUser;
            using var key = baseKey.OpenSubKey(subKey);
            return key?.GetValue(valueName) != null;
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    public static void SetRegistryValue(string subKey, string valueName, int value, bool useHklm = false, bool flushKey = false)
    {
        try
        {
            var baseKey = useHklm ? Registry.LocalMachine : Registry.CurrentUser;
            using var key = baseKey.CreateSubKey(subKey);
            key?.SetValue(valueName, value, RegistryValueKind.DWord);
            if (flushKey)
            {
                key?.Flush();
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Registry write error for {Root}\\{SubKey}\\{ValueName}", useHklm ? "HKLM" : "HKCU", subKey, valueName);
        }
    }

    [SupportedOSPlatform("windows")]
    public static bool TrySetStringValue(string subKey, string valueName, string value, bool useHklm = false, bool flushKey = false)
    {
        try
        {
            var baseKey = useHklm ? Registry.LocalMachine : Registry.CurrentUser;
            using var key = baseKey.CreateSubKey(subKey);
            if (key == null) return false;
            key.SetValue(valueName, value, RegistryValueKind.String);
            if (flushKey)
            {
                key.Flush();
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Registry string write skipped for {Root}\\{SubKey}\\{ValueName}", useHklm ? "HKLM" : "HKCU", subKey, valueName);
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    public static void DeleteRegistryValue(string subKey, string valueName, bool useHklm = false, bool flushKey = false)
    {
        try
        {
            var baseKey = useHklm ? Registry.LocalMachine : Registry.CurrentUser;
            using var key = baseKey.OpenSubKey(subKey, true);
            if (key == null) return;
            key.DeleteValue(valueName, false);
            if (flushKey)
            {
                key.Flush();
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Registry delete error for {Root}\\{SubKey}\\{ValueName}", useHklm ? "HKLM" : "HKCU", subKey, valueName);
        }
    }

    [SupportedOSPlatform("windows")]
    public static void DeleteRegistrySubKeyTree(string subKey, bool useHklm = false)
    {
        try
        {
            var baseKey = useHklm ? Registry.LocalMachine : Registry.CurrentUser;
            baseKey.DeleteSubKeyTree(subKey, false);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Registry delete subkey tree error for {Root}\\{SubKey}", useHklm ? "HKLM" : "HKCU", subKey);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CleanupUserSidHivePolicies(string userSid)
    {
        try
        {
            foreach (string name in SystemPolicyValueNames)
            {
                DeleteUsersRegistryValue($@"{userSid}\{Constants.SystemPolicySubKey}", name);
            }
            foreach (string name in ExplorerPolicyValueNames)
            {
                DeleteUsersRegistryValue($@"{userSid}\{Constants.ExplorerPolicySubKey}", name);
            }
            foreach (string name in GroupPolicyExplorerValueNames)
            {
                DeleteUsersRegistryValue($@"{userSid}\{Constants.GroupPolicyExplorerSubKey}", name);
            }
            DeleteUsersRegistryValue($@"{userSid}\Control Panel\Desktop", "LowLevelHooksTimeout");
            DeleteUsersRegistryValue($@"{userSid}\{Constants.RunSubKey}", Constants.UserRunValueName);
        }
        catch { }
    }

    [SupportedOSPlatform("windows")]
    private static void DeleteUsersRegistryValue(string subKeyUnderUsers, string valueName)
    {
        try
        {
            using var key = Registry.Users.OpenSubKey(subKeyUnderUsers, writable: true);
            key?.DeleteValue(valueName, throwOnMissingValue: false);
        }
        catch { }
    }

    [SupportedOSPlatform("windows")]
    private static void RestoreKeyboardFilterStatic(RecoveryState? state, ILogger log)
    {
        try
        {
            var scope = new ManagementScope(@"\\.\root\standardcimv2\embedded");
            scope.Connect();

            if (!string.IsNullOrEmpty(state?.OriginalWekfDisableForAdminValue))
            {
                var querySettings = new ObjectQuery("SELECT * FROM WEKF_Settings WHERE Name='DisableKeyboardFilterForAdministrators'");
                using var searcherSettings = new ManagementObjectSearcher(scope, querySettings);
                foreach (ManagementObject obj in searcherSettings.Get())
                {
                    obj["Value"] = state.OriginalWekfDisableForAdminValue;
                    obj.Put();
                }
            }

            if (!string.IsNullOrEmpty(state?.OriginalWekfForceOffAccessibilityValue))
            {
                var queryAccessibility = new ObjectQuery("SELECT * FROM WEKF_Settings WHERE Name='ForceOffAccessibility'");
                using var searcherAccessibility = new ManagementObjectSearcher(scope, queryAccessibility);
                foreach (ManagementObject obj in searcherAccessibility.Get())
                {
                    obj["Value"] = state.OriginalWekfForceOffAccessibilityValue;
                    obj.Put();
                }
            }

            var queryKeys = new ObjectQuery("SELECT * FROM WEKF_PredefinedKey WHERE Id='Ctrl+Alt+Del' OR Id='Ctrl+Alt+Delete'");
            using var searcherKeys = new ManagementObjectSearcher(scope, queryKeys);
            foreach (ManagementObject obj in searcherKeys.Get())
            {
                obj["Enabled"] = state?.OriginalWekfCtrlAltDelEnabled ?? false;
                obj.Put();
            }

            try
            {
                using var wekfClass = new ManagementClass(scope, new ManagementPath("WEKF_PredefinedKey"), null);
                wekfClass.InvokeMethod("Disable", new object[] { "Ctrl+Alt+Del" });
            }
            catch { }

            log.Information("Recovery: WEKF settings successfully restored");
        }
        catch (Exception ex)
        {
            log.Debug(ex, "Recovery: WEKF unavailable during cleanup.");
        }
    }
}
