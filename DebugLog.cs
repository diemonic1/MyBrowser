using System.Diagnostics;
using System.IO;

namespace MyBrowser.Next;

/// <summary>
/// ВРЕМЕННЫЙ журнал для разбора средней кнопки (закрытие вкладок, папки закладок): %APPDATA%\MyBrowser\debug-input.log.
/// Лежит открытым текстом, поэтому ни заголовков, ни адресов, ни названий в нём быть не должно — ни у одного профиля. В экспорт не входит.
/// Убрать вместе с вызовами, когда причина найдена.
/// </summary>
public static class DebugLog
{
    private static readonly object Lock = new();
    private static string File_ => Path.Combine(Store.Dir, "debug-input.log");

    public static void Write(string text)
    {
        try
        {
            var line = $"{DateTime.Now:HH:mm:ss.fff}  {text}\n";
            lock (Lock)
            {
                Directory.CreateDirectory(Store.Dir);
                if (File.Exists(File_) && new FileInfo(File_).Length > 4_000_000) File.Delete(File_);
                File.AppendAllText(File_, line);
            }
        }
        catch { /* журнал не критичен */ }
    }

    /// <summary>Кто вызвал: цепочка методов (без самого журнала).</summary>
    public static string Stack(int frames = 8)
    {
        try
        {
            var st = new StackTrace(2, false);
            var names = st.GetFrames().Take(frames)
                .Select(f => f.GetMethod() is { } m ? $"{m.DeclaringType?.Name}.{m.Name}" : "?");
            return string.Join(" <- ", names);
        }
        catch { return "?"; }
    }
}
