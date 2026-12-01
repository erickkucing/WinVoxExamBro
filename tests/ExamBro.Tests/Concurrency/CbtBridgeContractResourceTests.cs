using System.Reflection;
using System.Text.RegularExpressions;
using Xunit;

namespace ExamBro.Tests.Concurrency;

/// <summary>
/// Ensures shared WebView2 JS contract resources (cbt-bridge.js and native password reveal suppression)
/// remain present, well-formed, and wired cleanly into WebView2 host windows.
/// </summary>
public class CbtBridgeContractResourceTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "ExamBro.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string FindBridgeScriptPath() =>
        Path.Combine(FindRepoRoot(), "src", "ExamBro.Exam", "Resources", "cbt-bridge.js");

    [Fact]
    public void SharedCbtBridgeJs_ExistsAndDefinesRequiredHandlers()
    {
        string path = FindBridgeScriptPath();
        Assert.True(File.Exists(path), $"Shared bridge script not found at {path}");

        string content = File.ReadAllText(path);
        Assert.False(string.IsNullOrWhiteSpace(content));

        Assert.Contains("window.LouisVoxExamApp", content);
        Assert.Contains("CBT_CONFIG", content);
        Assert.Contains("CBT_VIOLATION", content);
        Assert.Contains("CBT_UNLOCKED", content);
        Assert.Contains("CBT_FINISHED", content);
        Assert.Contains("/violation", content);
        Assert.Contains("/answer", content);
        Assert.Contains("anti-cheat-fullscreen-gate", content);
        Assert.Contains("data-is-exambrowser", content);
    }

    [Fact]
    public void WebViewPasswordUiPolicy_GetSuppressNativeRevealScript_SuppressesNativeIconsSafelyAndIdempotently()
    {
        var coreAssembly = typeof(ExamBro.Core.Constants).Assembly;
        var policyType = coreAssembly.GetType("ExamBro.Core.Navigation.WebViewPasswordUiPolicy", throwOnError: false);
        Assert.NotNull(policyType);
        Assert.True(policyType!.IsPublic, "WebViewPasswordUiPolicy must be public for ExamBro.Exam and ExamBro.Config.");

        var method = policyType.GetMethod(
            "GetSuppressNativeRevealScript",
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types: Type.EmptyTypes,
            modifiers: null);
        Assert.NotNull(method);
        Assert.Equal(typeof(string), method!.ReturnType);

        string? script = method.Invoke(null, null) as string;
        Assert.False(string.IsNullOrWhiteSpace(script));

        // Must never inject duplicate web toggle buttons
        Assert.DoesNotContain("<button", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-password-toggle", script, StringComparison.OrdinalIgnoreCase);
        Assert.False(
            Regex.IsMatch(script!, @"createElement\s*\(\s*['""]button['""]", RegexOptions.IgnoreCase),
            "Suppression script must not create <button> elements inside web pages.");

        // Must use idempotent adoptedStyleSheets + <style> helper ID
        Assert.Contains("exambro-hide-native-password-reveal", script, StringComparison.Ordinal);
        Assert.Contains("adoptedStyleSheets", script, StringComparison.Ordinal);
        Assert.True(
            Regex.IsMatch(script, @"createElement\s*\(\s*['""]style['""]", RegexOptions.IgnoreCase),
            "Suppression script must include a <style> fallback for strict environments.");

        // Must separate ::-ms-reveal and ::-ms-clear into distinct rules (avoid comma-joined selector invalidation)
        string withoutLineComments = Regex.Replace(script, @"(?m)^\s*//.*$", string.Empty);
        var ruleMatches = Regex.Matches(
            withoutLineComments,
            @"((?:[^;{}\r\n]|,\s*\r?\n)*::-ms-(?:reveal|clear)[^;{}\r\n]*)\{([^{}]*)\}");

        bool hasSeparateReveal = false;
        bool hasSeparateClear = false;
        foreach (Match match in ruleMatches)
        {
            string selector = match.Groups[1].Value;
            string body = match.Groups[2].Value;
            bool mentionsReveal = selector.Contains("::-ms-reveal", StringComparison.OrdinalIgnoreCase);
            bool mentionsClear = selector.Contains("::-ms-clear", StringComparison.OrdinalIgnoreCase);

            Assert.False(
                mentionsReveal && mentionsClear,
                $"Selector '{selector.Trim()}' combines ::-ms-reveal and ::-ms-clear in one rule (CSS invalidation hazard).");

            if (!Regex.IsMatch(body, @"display\s*:\s*none\s*!important", RegexOptions.IgnoreCase))
            {
                continue;
            }

            if (mentionsReveal) hasSeparateReveal = true;
            if (mentionsClear) hasSeparateClear = true;
        }

        Assert.True(hasSeparateReveal, "Expected a separate CSS rule hiding ::-ms-reveal with 'display: none !important'.");
        Assert.True(hasSeparateClear, "Expected a separate CSS rule hiding ::-ms-clear with 'display: none !important'.");
    }

    [Theory]
    [InlineData("src/ExamBro.Exam/Views/ExamWindow.xaml.cs")]
    [InlineData("src/ExamBro.Config/Views/TestUrlWindow.xaml.cs")]
    public void WebViewHostWindows_RegisterSuppressNativeRevealPolicyOnDocumentCreated(string relativePath)
    {
        string fullPath = Path.Combine(FindRepoRoot(), relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(fullPath), $"Host window source file not found: {fullPath}");

        string source = File.ReadAllText(fullPath);
        string withoutLineComments = Regex.Replace(source, @"(?m)^\s*//.*$", string.Empty);

        Assert.Contains("WebViewPasswordUiPolicy.GetSuppressNativeRevealScript()", withoutLineComments, StringComparison.Ordinal);

        bool passesDirectly = Regex.IsMatch(
            withoutLineComments,
            @"AddScriptToExecuteOnDocumentCreatedAsync\s*\(\s*WebViewPasswordUiPolicy\.GetSuppressNativeRevealScript\s*\(\s*\)\s*\)");

        bool passesViaLocalVar = Regex.IsMatch(
            withoutLineComments,
            @"\b([a-zA-Z_]\w*)\s*=\s*WebViewPasswordUiPolicy\.GetSuppressNativeRevealScript\s*\(\s*\)\s*;[\s\S]{0,600}?AddScriptToExecuteOnDocumentCreatedAsync\s*\(\s*\1\s*\)");

        Assert.True(
            passesDirectly || passesViaLocalVar,
            $"{relativePath} must pass WebViewPasswordUiPolicy.GetSuppressNativeRevealScript() into AddScriptToExecuteOnDocumentCreatedAsync.");

        Assert.DoesNotContain("::-ms-reveal", withoutLineComments, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("::-ms-clear", withoutLineComments, StringComparison.OrdinalIgnoreCase);
    }
}
