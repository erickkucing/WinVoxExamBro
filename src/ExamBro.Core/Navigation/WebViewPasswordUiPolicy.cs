using System.IO;

namespace ExamBro.Core.Navigation;

/// <summary>
/// Supplies shared WebView2 document-creation scripts governing password input UI behavior
/// across both ExamBro.Exam and ExamBro.Config browser hosts.
/// </summary>
public static class WebViewPasswordUiPolicy
{
    private const string SuppressNativeRevealResourceName =
        "ExamBro.Core.Resources.hide-native-password-reveal.js";

    private static readonly Lazy<string> SuppressNativeRevealScript =
        new(LoadSuppressNativeRevealScript);

    /// <summary>
    /// Returns the idempotent JavaScript snippet that suppresses Edge/WebView2 native
    /// password reveal and clear icons without altering host-page toggle controls.
    /// </summary>
    public static string GetSuppressNativeRevealScript() => SuppressNativeRevealScript.Value;

    private static string LoadSuppressNativeRevealScript()
    {
        var assembly = typeof(WebViewPasswordUiPolicy).Assembly;
        using var stream = assembly.GetManifestResourceStream(SuppressNativeRevealResourceName)
            ?? throw new InvalidOperationException(
                $"Embedded resource {SuppressNativeRevealResourceName} not found.");
        using var reader = new StreamReader(stream);
        string script = reader.ReadToEnd();
        if (string.IsNullOrWhiteSpace(script))
        {
            throw new InvalidOperationException(
                $"Embedded resource {SuppressNativeRevealResourceName} is empty.");
        }

        return script;
    }
}
