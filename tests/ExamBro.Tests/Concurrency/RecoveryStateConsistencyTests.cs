using ExamBro.Core.Recovery;
using Xunit;

namespace ExamBro.Tests.Concurrency;

/// <summary>
/// H-02 regression tests for RecoveryState self-contained PowerShell script generation
/// and H-09 consistency checks.
/// </summary>
public class RecoveryStateConsistencyTests
{
    [Fact]
    public void BuildPowerShellRecoveryScript_ChecksForRunningExamProcessBeforeModifyingPolicies()
    {
        var state = new RecoveryState
        {
            UserSid = "S-1-5-21-100-200-300-1001"
        };

        string script = state.BuildPowerShellRecoveryScript();

        // Must inspect both executable process names before wiping policies or deleting recovery state
        Assert.Contains("Get-Process", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ExamBro.Exam", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LouisVox ExamBro", script, StringComparison.OrdinalIgnoreCase);

        int processCheckIdx = script.IndexOf("Get-Process", StringComparison.OrdinalIgnoreCase);
        int cleanupCallIdx = script.IndexOf("Clear-KnownLockdownPolicies 'Registry::", StringComparison.OrdinalIgnoreCase);
        Assert.True(processCheckIdx >= 0 && cleanupCallIdx > processCheckIdx,
            "Active process guard must execute BEFORE any Clear-KnownLockdownPolicies call.");
    }

    [Fact]
    public void LoadLatest_SelectsNewestRecoveryStateRegardlessOfPathOrder()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"exambro_reclat_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string pathA = Path.Combine(tempDir, "sys_recovery.json");
            string pathB = Path.Combine(tempDir, "usr_recovery.json");

            var olderState = new RecoveryState
            {
                UserSid = "S-1-5-OLD",
                Timestamp = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc)
            };
            File.WriteAllText(pathA, System.Text.Json.JsonSerializer.Serialize(olderState));

            var newerState = new RecoveryState
            {
                UserSid = "S-1-5-NEW",
                Timestamp = new DateTime(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc)
            };
            File.WriteAllText(pathB, System.Text.Json.JsonSerializer.Serialize(newerState));

            var loaded1 = RecoveryState.LoadLatest(pathA, pathB);
            var loaded2 = RecoveryState.LoadLatest(pathB, pathA);

            Assert.NotNull(loaded1);
            Assert.NotNull(loaded2);
            Assert.Equal("S-1-5-NEW", loaded1!.UserSid);
            Assert.Equal("S-1-5-NEW", loaded2!.UserSid);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void BuildScheduledTaskXml_UsesQueuePolicy_AndRunsFastBatchBeforePowerShell()
    {
        string xml = RecoveryState.BuildScheduledTaskXml(@"C:\ProgramData\LouisVox ExamBro\recovery\restore-kiosk.ps1");

        Assert.Contains("<MultipleInstancesPolicy>Queue</MultipleInstancesPolicy>", xml);
        Assert.DoesNotContain("IgnoreNew", xml);

        int cmdIdx = xml.IndexOf("<Command>cmd.exe</Command>", StringComparison.OrdinalIgnoreCase);
        int psIdx = xml.IndexOf("<Command>powershell.exe</Command>", StringComparison.OrdinalIgnoreCase);
        Assert.True(cmdIdx >= 0 && psIdx > cmdIdx,
            "Fast native cmd.exe batch cleanup must execute BEFORE powershell.exe in Scheduled Task Actions.");
        Assert.Contains("restore-kiosk.cmd", xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("restore-kiosk.ps1", xml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildPowerShellRecoveryScript_CleansRunHooks_BroadcastsPolicySettingChange_AndRefreshesStartMenu()
    {
        var state = new RecoveryState
        {
            UserSid = "S-1-5-21-100-200-300-1001",
            UserHivePath = @"C:\Users\Student\NTUSER.DAT"
        };

        string script = state.BuildPowerShellRecoveryScript();

        Assert.Contains("LouisVoxExamBroRecovery", script);
        Assert.Contains("!LouisVoxExamBroRecovery", script);
        Assert.Contains(@"Software\Microsoft\Windows\CurrentVersion\Run", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"Software\Microsoft\Windows\CurrentVersion\RunOnce", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LouisVoxExamBro_UserRecovery", script);
        Assert.Contains("0x001A", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("'Policy'", script);
        Assert.Contains("StartMenuExperienceHost", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Start-Sleep -Milliseconds 150", script);
    }

    [Fact]
    public void BuildBatchRecoveryScript_HasLocaleIndependentExamGuard_NativeRegCleanup_AndShortRunCommands()
    {
        string userCmd = RecoveryState.BuildUserRunCommand();
        string machineCmd = RecoveryState.BuildMachineRunOnceCommand();

        Assert.True(userCmd.Length < 200, $"User Run command exceeded safe limit: {userCmd.Length}");
        Assert.True(machineCmd.Length < 200, $"Machine RunOnce command exceeded safe limit: {machineCmd.Length}");
        Assert.Contains("restore-kiosk.cmd", userCmd, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("restore-kiosk.cmd", machineCmd, StringComparison.OrdinalIgnoreCase);

        var state = new RecoveryState
        {
            UserSid = "S-1-5-21-100-200-300-1001"
        };
        state.OriginalRegistryValues[@"HKCU\Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\NoClose"] = null;
        state.OriginalRegistryValues[@"HKLM\Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\NoLogoff"] = 0;

        string batch = state.BuildBatchRecoveryScript();

        int tasklistIdx = batch.IndexOf("tasklist /FO CSV /NH", StringComparison.OrdinalIgnoreCase);
        int findstrIdx = batch.IndexOf("findstr", StringComparison.OrdinalIgnoreCase);
        int regDelIdx = batch.IndexOf("reg.exe delete", StringComparison.OrdinalIgnoreCase);
        Assert.True(tasklistIdx >= 0 && findstrIdx > tasklistIdx && regDelIdx > findstrIdx,
            "Locale-independent tasklist+findstr active exam guard must run BEFORE reg.exe delete.");

        Assert.Contains("ExamBro.Exam.exe", batch, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LouisVox ExamBro.exe", batch, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NoClose", batch, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"HKEY_USERS\S-1-5-21-100-200-300-1001", batch, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("reg.exe add", batch, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("taskkill /F /IM StartMenuExperienceHost.exe", batch, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LouisVoxExamBroRecovery", batch, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("!LouisVoxExamBroRecovery", batch, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("start \"\" /b", batch, StringComparison.OrdinalIgnoreCase);
    }
}
