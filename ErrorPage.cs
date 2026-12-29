using System.IO;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Our own error page ("No connection", "Site not found", bad certificate) instead of the Microsoft Edge page. Everything is done by the script
/// Assets/error-page.js: it fires only on the engine's internal error pages and covers them with its own (docs/ARCHITECTURE.md, item 56).
/// </summary>
internal static class ErrorPage
{
    private static readonly string Script = Load();
    private static readonly string Texts = L.Page("error_page.");

    /// <summary>Call before the first navigation of the page.</summary>
    public static void Attach(CoreWebView2 cw)
    {
        var c = Look.Accent;
        _ = cw.AddScriptToExecuteOnDocumentCreatedAsync(Script.Replace("/*accent*/", $"#{c.R:X2}{c.G:X2}{c.B:X2}").Replace("/*texts*/", Texts));
    }

    private static string Load()
    {
        using var stream = typeof(ErrorPage).Assembly.GetManifestResourceStream("error-page.js")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
