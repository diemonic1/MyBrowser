using System.Text;
using System.Text.Json;

namespace MyBrowser;

/// <summary>
/// Цвет профиля. Не выбран — берётся из набора по id: выглядит случайным, но одинаков на всех устройствах и нигде не хранится.
/// Выбранный руками лежит в <see cref="ProfileInfo.Color"/> и синхронизируется своей записью pcolor/&lt;id&gt;.
/// Набор, расчёт и примеры — часть протокола (docs/SYNC.md, 5.1; sync-vectors.json, profileColor): Android считает то же самое.
/// </summary>
public static class ProfileColor
{
    public const string Key = "pcolor/";

    /// <summary>Порядок важен: от него зависит, какой цвет достанется профилю. Такого же, как у инкогнито (#554AD9), нет; ближе всех синий #2F5FD0.</summary>
    public static readonly IReadOnlyList<string> Palette =
    [
        "#FF4060", "#C43300", "#EE7430", "#946320", "#C29200", "#8AA80F",
        "#0A8F35", "#22AD96", "#107C96", "#1FA2FF", "#2F5FD0", "#CC1A73",
    ];

    /// <summary>FNV-1a (32 бита) от UTF-8.</summary>
    public static uint HashOf(string id)
    {
        var h = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(id)) h = unchecked((h ^ b) * 16777619u);
        return h;
    }

    public static string Default(string id) => Palette[(int)(HashOf(id) % (uint)Palette.Count)];

    /// <summary>Каким цветом показывать профиль.</summary>
    public static string Of(ProfileInfo p) => Normal(p.Color) ?? Default(p.Id);

    /// <summary>«#RRGGBB» большими буквами; null — это не цвет.</summary>
    public static string? Normal(string? text) =>
        text is { Length: 7 } && text[0] == '#' && text.Skip(1).All(char.IsAsciiHexDigit) ? text.ToUpperInvariant() : null;

    /// <summary>На светлом цвете белая буква не видна — нужна тёмная.</summary>
    public static bool NeedsDarkLetter(string color)
    {
        var c = Convert.ToInt32(color[1..], 16);
        return 299 * (c >> 16) + 587 * (c >> 8 & 255) + 114 * (c & 255) > 160_000;
    }

    // ───────────────────────────── синхронизация ─────────────────────────────

    /// <summary>Записи о выбранных цветах; у цвета по умолчанию записи нет.</summary>
    public static void Capture(IEnumerable<ProfileInfo> profiles, IDictionary<string, string> map)
    {
        foreach (var p in profiles)
            if (Normal(p.Color) is { } color) map[Key + p.Id] = SyncProfile.Text(color);
    }

    /// <summary>
    /// Цвета с другого устройства; возвращает профили, у которых цвет сменился. В <paramref name="done"/> не попадает цвет профиля,
    /// которого здесь ещё нет: он подождёт его. <paramref name="isDeleted"/> — профиль (id) удалён на другом устройстве: вместе с ним
    /// удалён и цвет, но здесь профиль ещё жив, и пользователь может его оставить (SyncHub.AskDeletedProfilesAsync).
    /// </summary>
    public static List<ProfileInfo> Apply(IReadOnlyCollection<ProfileInfo> profiles, IReadOnlyDictionary<string, string?> changes, ICollection<string> done, Func<string, bool> isDeleted)
    {
        var changed = new List<ProfileInfo>();
        foreach (var (k, value) in changes)
        {
            if (!k.StartsWith(Key, StringComparison.Ordinal)) continue;
            var id = k[Key.Length..];
            var color = value == null ? null : Read(value);
            var skip = !ProfileStore.IsSafeId(id) || (value == null ? isDeleted(id) : color == null);
            var p = profiles.FirstOrDefault(x => x.Id == id);
            if (p == null && !skip && value != null) continue;
            done.Add(k);
            if (p == null || skip || p.Color == color) continue;
            p.Color = color;
            changed.Add(p);
        }
        return changed;
    }

    /// <summary>
    /// Настройки перезаписала прежняя версия программы, не знающая цветов (её запускали на тех же данных): выбранные цвета
    /// возвращаются из состояния синхронизации, иначе их пропажа выглядела бы как «вернули по умолчанию».
    /// </summary>
    public static bool Restore(IEnumerable<ProfileInfo> profiles, SyncState state)
    {
        var any = false;
        lock (state)
            foreach (var p in profiles)
                if (Normal(p.Color) == null && state.Items.TryGetValue(Key + p.Id, out var it) && it.Expected is { } value && Read(value) is { } color)
                {
                    p.Color = color;
                    any = true;
                }
        return any;
    }

    /// <summary>Значение записи; null — не строка или не цвет.</summary>
    public static string? Read(string json)
    {
        try { return Normal(JsonSerializer.Deserialize<string>(json)); }
        catch (JsonException) { return null; }
    }
}
