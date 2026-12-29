using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyBrowser;

/// <summary>
/// Имя основного профиля. Пока пользователь его не менял, показывается имя по умолчанию на языке интерфейса, а хранится и синхронизируется
/// слово, с которым профиль создали. Набрали руками как раз такое слово — об этом говорит <see cref="ProfileInfo.TypedName"/>, запись pname/default.
/// Правила и примеры — часть протокола (docs/SYNC.md, 5.1; sync-vectors.json, mainName): Android считает то же самое.
/// </summary>
public static class MainName
{
    public const string Key = "pname/";
    /// <summary>Запись есть только у основного профиля.</summary>
    public const string Record = Key + ProfileStore.DefaultId;
    private const string Profile = ProfileRecords.Profile + ProfileStore.DefaultId;

    /// <summary>Слова, с которыми создавали основной профиль. Список не меняется и с новыми языками: у другой версии он был бы другим.</summary>
    public static readonly IReadOnlyList<string> Words = ["Основной", "Main"];

    /// <summary>Имени не набирали. <paramref name="typed"/> — слово, набранное руками.</summary>
    public static bool IsUntouched(string name, string? typed) => Words.Contains(name) && name != typed;

    /// <summary>Как показывать профиль.</summary>
    public static string Shown(ProfileInfo p) => p.IsDefault && IsUntouched(p.StoredName, p.TypedName) ? L.T("profiles.default_name") : p.StoredName;

    /// <summary>С каким словом создать основной профиль: <paramref name="byLanguage"/> — имя по умолчанию на языке интерфейса.</summary>
    public static string First(string byLanguage) => Words.Contains(byLanguage) ? byLanguage : "Main";

    /// <summary>Пользователь набрал имя. То же, что и так показано, — не правка: язык сменят, и имя сменится тоже.</summary>
    public static void Rename(ProfileInfo p, string name)
    {
        if (name == Shown(p)) return;
        p.StoredName = name;
        if (p.IsDefault && Words.Contains(name)) p.TypedName = name;
    }

    // ───────────────────────────── синхронизация ─────────────────────────────

    public static void Capture(IEnumerable<ProfileInfo> profiles, IDictionary<string, string> map)
    {
        if (profiles.FirstOrDefault(p => p.IsDefault)?.TypedName is { } typed) map[Record] = SyncProfile.Text(typed);
    }

    /// <summary>Запись с другого устройства; true — отметка сменилась.</summary>
    public static bool Apply(IEnumerable<ProfileInfo> profiles, IReadOnlyDictionary<string, string?> changes, ICollection<string> done)
    {
        if (!changes.TryGetValue(Record, out var value)) return false;
        done.Add(Record);
        if (profiles.FirstOrDefault(p => p.IsDefault) is not { } main || value != null && Read(value) == null) return false;
        var typed = value == null ? null : Read(value);
        if (main.TypedName == typed) return false;
        main.TypedName = typed;
        return true;
    }

    /// <summary>Значение записи; null — не строка.</summary>
    public static string? Read(string json)
    {
        try { return JsonSerializer.Deserialize<string>(json); }
        catch (JsonException) { return null; }
    }

    private static string? NameOf(string? profile)
    {
        try { return profile != null && JsonNode.Parse(profile) is JsonObject o && o["n"] is JsonValue n && n.TryGetValue<string>(out var name) ? name : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>Эта запись — основной профиль с нетронутым именем. Впервые попав в общие данные, она старее любого набранного имени.</summary>
    public static bool IsUntouched(string key, IReadOnlyDictionary<string, string> local) =>
        key == Profile && NameOf(local.GetValueOrDefault(Profile)) is { } name && IsUntouched(name, local.GetValueOrDefault(Record) is { } typed ? Read(typed) : null);

    /// <summary>
    /// Слово по умолчанию набрали снова, а отметка о нём уже есть: она пишется ещё раз, вместе с именем. Иначе отметка с другого устройства, где без связи
    /// набрали другое слово, оказалась бы новее, а имя — старее, и его сочли бы нетронутым. Вызывать до слияния с чужими записями.
    /// </summary>
    public static void Retype(SyncState state, IEnumerable<ProfileRecords.Edit> edits, string device)
    {
        if (edits.FirstOrDefault(e => e.Key == Profile) is not { } edit || !edit.Changed("n") || NameOf(edit.Mine.ToJsonString()) is not { } name || !Words.Contains(name)) return;
        if (state.Items.TryGetValue(Record, out var it) && it.Shared is { } value && !it.HasL && Read(value) == name && it.S < edit.Time) SyncState.Change(it, value, edit.Time, device);
    }

    /// <summary>
    /// Первая синхронизация с заполненным облаком, после слияния: здесь имя набрали, а в облаке оно нетронуто — побеждает набранное.
    /// Во всём остальном главнее облако.
    /// </summary>
    public static void KeepTyped(SyncState state, IReadOnlyDictionary<string, string> local, long now, string device)
    {
        if (NameOf(local.GetValueOrDefault(Profile)) is not { } mine || IsUntouched(Profile, local)) return;
        if (!state.Items.TryGetValue(Profile, out var it) || NameOf(it.Shared) is not { } shared) return;
        var typed = state.Items.GetValueOrDefault(Record);
        if (!IsUntouched(shared, typed?.Shared is { } word ? Read(word) : null)) return;
        var value = JsonNode.Parse(it.V!)!;
        value["n"] = mine;
        var here = it.Expected;
        SyncState.Change(it, value.ToJsonString(SyncProfile.Json), now, device);
        it.SetLocal(here);
        it.P = it.HasL;
        if (Words.Contains(mine) && typed != null && (typed.Shared is not { } known || Read(known) != mine)) SyncState.Change(typed, SyncProfile.Text(mine), now, device);
    }
}
