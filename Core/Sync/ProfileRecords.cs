using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyBrowser;

/// <summary>
/// Записи общих данных, которые принадлежат профилю. Удаляются вместе с ним, а если пользователь оставил удалённый в другом месте профиль —
/// возвращаются тоже вместе: без ключей его файлы ушли бы в облако без ключа профиля. Новую запись о профиле добавлять сюда
/// (<see cref="MainName.Record"/> здесь не нужна: основной профиль не удаляется).
/// </summary>
public static class ProfileRecords
{
    public const string Profile = "profile/", Crypto = "pcrypto/", Avatar = "avatar/";
    /// <summary>Всё, кроме самого профиля.</summary>
    private static readonly string[] Belongings = [Crypto, ProfileColor.Key, Avatar];

    /// <summary>Профиль живой для всех.</summary>
    private static bool IsAlive(SyncState state, string id) => state.Items.TryGetValue(Profile + id, out var it) && !it.X;

    /// <summary>Удалено на другом устройстве, но здесь ещё есть.</summary>
    private static bool IsGoneElsewhere(SyncItem it) => it is { X: true, HasL: true, L: not null };

    /// <summary>«Оставить»: профиль и всё, что ему принадлежит, снова живые, и для всех.</summary>
    public static void Restore(SyncState state, string id, long now, string device)
    {
        foreach (var kind in Belongings.Prepend(Profile))
            if (state.Items.TryGetValue(kind + id, out var it) && IsGoneElsewhere(it)) SyncState.Change(it, it.L, now, device);
    }

    /// <summary>Записи, удалённые вместе со своим профилем, о котором пользователя ещё не спросили: ключ записи → время удаления.</summary>
    public static Dictionary<string, long> DeletedWithProfile(SyncState state)
    {
        var result = new Dictionary<string, long>();
        foreach (var (key, it) in state.Items)
            if (key.StartsWith(Profile, StringComparison.Ordinal) && IsGoneElsewhere(it))
                foreach (var kind in Belongings)
                    if (state.Items.TryGetValue(kind + key[Profile.Length..], out var own) && IsGoneElsewhere(own)) result[kind + key[Profile.Length..]] = own.S;
        return result;
    }

    /// <summary>
    /// Профиль ожил без ответа пользователя — его переименовали здесь или оставили на другом устройстве: то, что удалили вместе с ним
    /// (<paramref name="before"/> — до сверки), возвращается тоже. Или наоборот: здесь его переименовали позже, чем удалили там, и имя победило;
    /// в файле того устройства (<paramref name="documents"/>) профиль удалён в тот же миг, что и ключи, — значит, пароль отдельно не снимали.
    /// </summary>
    public static void RestoreRevived(SyncState state, IReadOnlyDictionary<string, long> before, IEnumerable<IReadOnlyDictionary<string, SyncItem>> documents, long now, string device)
    {
        void Return(string key, long deleted)
        {
            if (state.Items.TryGetValue(key, out var it) && IsGoneElsewhere(it) && it.S == deleted && IsAlive(state, key[(key.IndexOf('/') + 1)..]))
                SyncState.Change(it, it.L, now, device);
        }
        foreach (var (key, deleted) in before) Return(key, deleted);
        foreach (var items in documents)
            foreach (var (key, profile) in items)
                if (profile.X && key.StartsWith(Profile, StringComparison.Ordinal))
                    foreach (var kind in Belongings)
                        if (items.TryGetValue(kind + key[Profile.Length..], out var own) && own.X && own.S == profile.S && own.D == profile.D) Return(kind + key[Profile.Length..], own.S);
    }

    // ───────────────────────────── поля одной записи ─────────────────────────────

    /// <summary>Поля <c>profile/&lt;id&gt;</c>, которые меняет пользователь, — каждое само по себе.</summary>
    private static readonly string[] Fields = ["n", "b"];

    /// <summary>Запись профиля, которую поменяли здесь: какой она была на устройстве, какой стала (и когда) и что было в общих данных.</summary>
    public sealed record Edit(string Key, JsonObject Base, JsonObject Mine, long Time, SyncItem Shared)
    {
        public bool Changed(string field) => !JsonNode.DeepEquals(Base[field], Mine[field]);
    }

    /// <summary>Живые записи профилей до сверки: здешний вид и общий.</summary>
    public static Dictionary<string, (string Here, SyncItem Shared)> Before(SyncState state) =>
        state.Items.Where(i => i.Key.StartsWith(Profile, StringComparison.Ordinal) && !i.Value.X && i.Value.Expected != null)
            .ToDictionary(i => i.Key, i => (i.Value.Expected!, i.Value.Public()));

    /// <summary>Что из <paramref name="before"/> поменяли здесь. Вызывать после сверки со своими данными, до слияния с чужими.</summary>
    public static List<Edit> Edits(SyncState state, IReadOnlyDictionary<string, (string Here, SyncItem Shared)> before)
    {
        var edits = new List<Edit>();
        foreach (var (key, (here, shared)) in before)
            if (state.Items.TryGetValue(key, out var it) && !it.X && it.S != shared.S && Object(here) is { } was && Object(it.V) is { } mine)
                edits.Add(new(key, was, mine, it.S, shared));
        return edits;
    }

    /// <summary>
    /// После слияния: запись одна на имя и уведомления, и устройство, ещё не видевшее чужого переименования, записало её целиком. Поменянное только
    /// с одной стороны берётся оттуда, где поменяли; поменяли с обеих — побеждает поздняя, как у всех записей.
    /// </summary>
    public static void MergeFields(SyncState state, IEnumerable<Edit> edits, IReadOnlyCollection<IReadOnlyDictionary<string, SyncItem>> documents, long now, string device)
    {
        foreach (var e in edits)
        {
            if (!state.Items.TryGetValue(e.Key, out var it) || it.X) continue;
            var theirs = e.Shared;
            foreach (var items in documents)
                if (items.TryGetValue(e.Key, out var r) && !r.X && IsLater(r, theirs.S, theirs.D)) theirs = r;
            if (Object(theirs.V) is not { } result) continue;
            var theyWin = IsLater(theirs, e.Time, device);
            foreach (var field in Fields)
                if (e.Changed(field) && (!theyWin || JsonNode.DeepEquals(e.Base[field], result[field]))) result[field] = e.Mine[field]?.DeepClone();
            if (JsonNode.DeepEquals(result, Object(it.V))) continue;
            var here = it.Expected;
            SyncState.Change(it, result.ToJsonString(SyncProfile.Json), now, device);
            it.SetLocal(here);
            it.P = it.HasL;
        }
    }

    private static bool IsLater(SyncItem it, long time, string device) => it.S > time || it.S == time && string.CompareOrdinal(it.D, device) > 0;

    private static JsonObject? Object(string? json)
    {
        try { return json == null ? null : JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Профили, у которых здесь пароль есть, а из общих данных его ключи удалены, хотя сам профиль жив: пароль сняли на другом устройстве
    /// или профиль вернулся без ключей (так делали версии до 2.0.153). По записям одно от другого не отличить — решает пользователь.
    /// </summary>
    public static List<string> LostKeys(SyncState state) =>
        state.Items.Where(i => i.Key.StartsWith(Crypto, StringComparison.Ordinal) && IsGoneElsewhere(i.Value) && IsAlive(state, i.Key[Crypto.Length..]))
            .Select(i => i.Key[Crypto.Length..]).ToList();

    /// <summary>
    /// Аватарка с другого устройства — в файл <paramref name="path"/> (<paramref name="value"/> null — удалена); false — картинка ещё не скачалась. <paramref name="profileDeleted"/> —
    /// вместе с ней удалён и сам профиль: до ответа пользователя файл остаётся, иначе «Оставить» было бы нечего вернуть.
    /// </summary>
    public static async Task<bool> ApplyAvatarAsync(string path, string? value, bool profileDeleted, Func<string, Task<byte[]?>> blob)
    {
        if (value == null)
        {
            if (!profileDeleted && File.Exists(path)) File.Delete(path);
            return true;
        }
        if (SyncEngine.HashOf(value) is not { } hash || await blob(hash) is not { } png) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, png);
        return true;
    }
}
