namespace ExamBro.Core;

/// <summary>
/// Application-wide constants for ExamBro.
/// </summary>
public static class Constants
{
    public const string AppVersion = "1.0.0";
    public const string AppName = "LouisVox ExamBro";

    /// <summary>Named mutex to enforce single-instance execution.</summary>
    public const string MutexName = @"Global\LouisVoxExamBro_SingleInstance_Mutex";

    /// <summary>AES-256-GCM nonce length in bytes.</summary>
    public const int NonceLength = 12;

    /// <summary>AES-256-GCM tag length in bytes.</summary>
    public const int TagLength = 16;

    /// <summary>AES-256 key length in bytes.</summary>
    public const int KeyLength = 32;

    /// <summary>PBKDF2 iteration count (meets OWASP 2024 recommendation).</summary>
    public const int PasswordIterations = 310_000;

    /// <summary>Salt length for password hashing.</summary>
    public const int SaltLength = 16;

    /// <summary>Binary version stamp written at the head of every encrypted config blob.</summary>
    public const int ConfigVersion = 1;

    /// <summary>Suffix appended to the WebView2 User-Agent string.</summary>
    public const string UserAgentSuffix = " ExamBro/1.0.0 ExamBrowser/1.0.0 LouisVox/1.0.0";

    /// <summary>Default keyboard shortcut to request exam exit.</summary>
    public const string DefaultExitShortcut = "Ctrl+C+B";

    /// <summary>Environment variable that activates dev-safe mode.</summary>
    public const string DevSafeEnvVar = "EXAMBRO_DEV";

    /// <summary>Application-specific entropy fed into DPAPI to isolate the master key.</summary>
    public static readonly byte[] AppEntropy =
    {
        0x45, 0x78, 0x61, 0x6D, 0x42, 0x72, 0x6F, 0x5F,
        0x53, 0x65, 0x63, 0x75, 0x72, 0x65, 0x5F, 0x4B,
        0x65, 0x79, 0x5F, 0x45, 0x6E, 0x74, 0x72, 0x6F,
        0x70, 0x79, 0x5F, 0x56, 0x31, 0x2E, 0x30, 0x2E
    };

    /// <summary>Directory of the running executable.</summary>
    public static string AppDirectory
    {
        get
        {
            try
            {
                if (!string.IsNullOrEmpty(Environment.ProcessPath))
                {
                    string? dir = Path.GetDirectoryName(Environment.ProcessPath);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    {
                        return dir;
                    }
                }
            }
            catch { }

            return AppDomain.CurrentDomain.BaseDirectory;
        }
    }

    /// <summary>Portable config file path in the application directory.</summary>
    public static string PortableConfigPath =>
        Path.Combine(AppDirectory, "exambro.cfg");

    /// <summary>Installed system-wide config file path under ProgramData.</summary>
    public static string SystemConfigFilePath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            AppName, "exambro.cfg");

    /// <summary>True when running from an installed Program Files directory rather than a portable folder.</summary>
    public static bool IsInstalledInProgramFiles
    {
        get
        {
            try
            {
                string fullAppDir = Path.GetFullPath(AppDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

                foreach (var special in new[]
                {
                    Environment.SpecialFolder.ProgramFiles,
                    Environment.SpecialFolder.ProgramFilesX86
                })
                {
                    string pf = Environment.GetFolderPath(special);
                    if (!string.IsNullOrWhiteSpace(pf))
                    {
                        string fullPf = Path.GetFullPath(pf)
                            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                        if (fullAppDir.StartsWith(fullPf, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
            }
            catch { }

            return false;
        }
    }

    /// <summary>
    /// Config file path: checks application directory first (portable mode),
    /// and only falls back to ProgramData when installed inside Program Files.
    /// </summary>
    public static string ConfigFilePath
    {
        get
        {
            // 1. Primary: exambro.cfg located in the application directory
            string localPath = PortableConfigPath;
            if (File.Exists(localPath))
            {
                return localPath;
            }

            // 2. System-wide ProgramData path ONLY when installed inside Program Files
            if (IsInstalledInProgramFiles && File.Exists(SystemConfigFilePath))
            {
                return SystemConfigFilePath;
            }

            // 3. Default fallback: stay strictly scoped to application directory
            return PortableConfigPath;
        }
    }

    /// <summary>Indicates whether the application is running in portable mode with local config.</summary>
    public static bool IsPortableMode => !ConfigFilePath.Equals(SystemConfigFilePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns all existing candidate configuration file paths in priority order.
    /// Keeps portable mode strictly isolated from ProgramData, working directory, or parent folders.
    /// </summary>
    public static IReadOnlyList<string> GetCandidateConfigPaths()
    {
        var results = new List<string>();

        if (File.Exists(PortableConfigPath))
        {
            results.Add(PortableConfigPath);
        }

        if (IsInstalledInProgramFiles && File.Exists(SystemConfigFilePath) &&
            !SystemConfigFilePath.Equals(PortableConfigPath, StringComparison.OrdinalIgnoreCase))
        {
            results.Add(SystemConfigFilePath);
        }

        return results;
    }

    /// <summary>Scheduled task name for automatic boot/logon recovery after hard power-off.</summary>
    public const string RecoveryScheduledTaskName = "LouisVoxExamBro_EmergencyRecovery";

    /// <summary>Scheduled task name for current-user logon recovery when standard users lack elevation.</summary>
    public const string UserRecoveryScheduledTaskName = "LouisVoxExamBro_UserRecovery";

    /// <summary>Machine-wide recovery directory under ProgramData accessible by SYSTEM at boot.</summary>
    public static string SystemRecoveryDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            AppName, "recovery");

    /// <summary>Machine-wide recovery state file under ProgramData.</summary>
    public static string SystemRecoveryFilePath =>
        Path.Combine(SystemRecoveryDirectory, "recovery.json");

    /// <summary>Self-contained PowerShell recovery script executed by Scheduled Task at boot/logon.</summary>
    public static string SystemRecoveryScriptPath =>
        Path.Combine(SystemRecoveryDirectory, "restore-kiosk.ps1");

    /// <summary>Fast native batch recovery script under ProgramData executed before Explorer shell loads.</summary>
    public static string SystemRecoveryCmdPath =>
        Path.Combine(SystemRecoveryDirectory, "restore-kiosk.cmd");

    /// <summary>User-writable recovery directory under LocalAppData for Standard User resilience.</summary>
    public static string UserRecoveryDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppName, "recovery");

    /// <summary>User-writable recovery state file inside LocalAppData recovery folder.</summary>
    public static string UserRecoveryFilePath =>
        Path.Combine(UserRecoveryDirectory, "recovery.json");

    /// <summary>User-writable PowerShell recovery script inside LocalAppData.</summary>
    public static string UserRecoveryScriptPath =>
        Path.Combine(UserRecoveryDirectory, "restore-kiosk.ps1");

    /// <summary>User-writable native batch recovery script inside LocalAppData.</summary>
    public static string UserRecoveryCmdPath =>
        Path.Combine(UserRecoveryDirectory, "restore-kiosk.cmd");

    /// <summary>Crash-recovery state file under LocalAppData.</summary>
    public static string RecoveryFilePath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppName, "recovery.json");

    /// <summary>WebView2 user data folder (InPrivate sessions).</summary>
    public static string WebView2DataFolder =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppName, "WebView2Profile");

    /// <summary>Rolling log folder under LocalAppData (user-writable without elevation).</summary>
    public static string LogFolder
    {
        get
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                return Path.Combine(localAppData, AppName, "logs");
            }

            return Path.Combine(AppDirectory, "logs");
        }
    }

    /// <summary>
    /// DPAPI-protected master key store path. Checks local application folder first,
    /// then falls back to ProgramData.
    /// </summary>
    public static string KeystorePath
    {
        get
        {
            string localKeystore = Path.Combine(AppDirectory, "keystore");
            if (File.Exists(localKeystore))
            {
                return localKeystore;
            }

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                AppName, "keystore");
        }
    }

    /// <summary>Registry path for user-level policies set during kiosk lock.</summary>
    public const string PolicyRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Policies";
    public const string SystemPolicySubKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\System";
    public const string ExplorerPolicySubKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    public const string GroupPolicyExplorerSubKey = @"Software\Policies\Microsoft\Windows\Explorer";
    public const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RunOnceSubKey = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    public const string UserRunValueName = "LouisVoxExamBroRecovery";
    public const string MachineRunOnceValueName = "!LouisVoxExamBroRecovery";
    public const string MachineRunOnceAltValueName = "LouisVoxExamBroRecovery";
}
