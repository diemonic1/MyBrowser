using System.IO;
using System.Text.Json.Nodes;

namespace MyBrowser;

/// <summary>
/// Настройка движка, которой нет среди его аргументов: «продолжать работу в фоне» выключено. С ней расширение с разрешением «background»
/// держит движок живым и после закрытия всех страниц (и всей программы), а Windows сообщает о новом фоновом приложении. Для профиля с паролем
/// это значило бы, что его папка остаётся распакованной (docs/ARCHITECTURE.md, п. 73). Само разрешение у расширений тоже убирается
/// (<see cref="ExtensionPackage.DropBackground"/>), здесь — на случай, если в папке осталась прежняя копия.
/// </summary>
public static class EngineSettings
{
    /// <summary>
    /// Дописывает настройку в «Local State» папки движка, остальное в нём не меняется: там же ключ, которым зашифрованы cookie. Не вышло — файл
    /// остаётся прежним. Движок этой папки ещё работает — ничего не делается: он переписал бы файл по-своему.
    /// </summary>
    /// <returns>Настройка в файле есть.</returns>
    public static bool StayOutOfBackground(string folder)
    {
        var dir = Path.Combine(folder, "EBWebView");
        var file = Path.Combine(dir, "Local State");
        var fresh = file + ".mybrowser";
        try
        {
            if (!DataTransfer.WaitForBrowserExit(Path.Combine(dir, "lockfile"), TimeSpan.Zero)) return false;
            JsonObject state;
            if (File.Exists(file))
            {
                if (JsonNode.Parse(File.ReadAllText(file)) is not JsonObject read) return false; // испорчен — разберётся сам движок
                state = read;
            }
            else state = new JsonObject();
            if (state["background_mode"] is not JsonObject mode) state["background_mode"] = mode = new JsonObject();
            if (mode["enabled"] is JsonValue on && on.TryGetValue<bool>(out var enabled) && !enabled) return true;
            mode["enabled"] = false;
            Directory.CreateDirectory(dir);
            using (var stream = new FileStream(fresh, FileMode.Create, FileAccess.Write))
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(state.ToJsonString()));
                stream.Flush(flushToDisk: true); // питание отключится — на месте либо прежний файл, либо новый целиком
            }
            File.Move(fresh, file, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
        {
            Journal.Log(ex);
            try { File.Delete(fresh); } catch { /* останется лишний файл */ }
            return false;
        }
    }
}
