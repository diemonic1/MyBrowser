using System.IO;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Своя страница ошибки («Нет подключения», «Сайт не найден», плохой сертификат) вместо страницы Microsoft Edge. Всё делает скрипт
/// Assets/error-page.js: он срабатывает только на внутренних страницах ошибок движка и закрывает их своей (docs/ARCHITECTURE.md, п. 56).
/// </summary>
internal static class ErrorPage
{
    private static readonly string Script = Load();
    private static readonly string Texts = L.Page("error_page.");

    /// <summary>Вызывать до первого перехода страницы.</summary>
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
