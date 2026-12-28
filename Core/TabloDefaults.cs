using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyBrowser;

/// <summary>
/// С чего начинается табло (Assets/tablo/panel.js). <c>defaults</c> и <c>items</c> — русский набор, он же действует, пока у профиля нет своих настроек.
/// У остальных языков набор другой (<c>sets</c>: по языку, «*» — всем, кого там нет), и он записывается в новый профиль сразу, файлом
/// настроек (<see cref="Starter"/>). Поэтому у профиля, который уже есть, от смены языка ничего не меняется, а на других устройствах он
/// выглядит так же: файл уходит в синхронизацию, как любые настройки табло.
/// </summary>
public static class TabloDefaults
{
    /// <summary>Чем набор языка отличается от русского; null — ничем.</summary>
    private static JsonObject? SetOf(JsonObject panel, string language)
    {
        var sets = panel["sets"] as JsonObject;
        return (sets?[Languages.Base(language)] ?? sets?["*"]) is JsonObject { Count: > 0 } set ? set : null;
    }

    /// <summary>Настройки для нового профиля; null — записывать нечего, подходит русский набор.</summary>
    public static JsonObject? Starter(JsonObject panel, string language)
    {
        if (SetOf(panel, language) is not { } set) return null;
        var starter = (JsonObject)set.DeepClone();
        starter["items"] = Items(panel, language);
        return starter;
    }

    /// <summary>Стандартные плитки языка, со своими id.</summary>
    public static JsonArray Items(JsonObject panel, string language)
    {
        var items = (JsonArray)(SetOf(panel, language)?["items"] ?? panel["items"])!.DeepClone();
        foreach (var item in items.OfType<JsonObject>())
        {
            item["id"] = NewId();
            foreach (var link in (item["items"] as JsonArray)?.OfType<JsonObject>() ?? []) link["id"] = NewId();
        }
        return items;
    }

    public static string NewId() => Guid.NewGuid().ToString("N")[..8];

    /// <summary>
    /// Файл настроек — нетронутый <see cref="Starter"/>: человек ещё ничего не менял. После любой правки в файле лежат все настройки, часы — всегда.
    /// </summary>
    public static bool IsStarter(byte[]? file)
    {
        if (file == null) return false;
        try { return JsonNode.Parse(file) is JsonObject o && o["items"] is JsonArray && !o.ContainsKey("clock"); }
        catch (JsonException) { return false; }
    }
}
