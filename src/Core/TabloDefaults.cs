using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyBrowser;

/// <summary>
/// What the tablo starts with (Assets/tablo/panel.js). <c>defaults</c> and <c>items</c> are the Russian set, which also applies while a profile has no settings of its own.
/// Other languages have a different set (<c>sets</c>: by language, "*" for all who are not there), and it is written into a new profile right away, as a settings
/// file (<see cref="Starter"/>). So an existing profile does not change when the language changes, and on other devices it looks
/// the same: the file goes into sync like any tablo settings.
/// </summary>
public static class TabloDefaults
{
    /// <summary>How the language's set differs from the Russian one; null: it does not.</summary>
    private static JsonObject? SetOf(JsonObject panel, string language)
    {
        var sets = panel["sets"] as JsonObject;
        return (sets?[Languages.Base(language)] ?? sets?["*"]) is JsonObject { Count: > 0 } set ? set : null;
    }

    /// <summary>Settings for a new profile; null: nothing to write, the Russian set fits.</summary>
    public static JsonObject? Starter(JsonObject panel, string language)
    {
        if (SetOf(panel, language) is not { } set) return null;
        var starter = (JsonObject)set.DeepClone();
        starter["items"] = Items(panel, language);
        return starter;
    }

    /// <summary>Standard tiles of a language, with their own ids.</summary>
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
    /// The settings file is an untouched <see cref="Starter"/>: the person has not changed anything yet. After any change the file holds all settings, the clock always.
    /// </summary>
    public static bool IsStarter(byte[]? file)
    {
        if (file == null) return false;
        try { return JsonNode.Parse(file) is JsonObject o && o["items"] is JsonArray && !o.ContainsKey("clock"); }
        catch (JsonException) { return false; }
    }
}
