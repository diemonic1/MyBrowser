using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyBrowser;

/// <summary>Готовый JSON-текст, который пишется и читается как есть.</summary>
public sealed class RawJsonConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        return doc.RootElement.GetRawText();
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteRawValue(value, skipInputValidation: true);
}

/// <summary>
/// Одна запись общих данных: закладка, приложение, настройка… Побеждает более позднее изменение (S, при равенстве — D).
/// L, HasL и P — только для этого устройства, в облако не уходят.
/// </summary>
public sealed class SyncItem
{
    /// <summary>Значение (JSON); null — удалено.</summary>
    [JsonPropertyName("v"), JsonConverter(typeof(RawJsonConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? V { get; set; }
    /// <summary>Когда изменили (мс UTC; 0 — было на устройстве до первой синхронизации).</summary>
    [JsonPropertyName("s")] public long S { get; set; }
    /// <summary>Какое устройство изменило.</summary>
    [JsonPropertyName("d")] public string D { get; set; } = "";
    /// <summary>Удалено.</summary>
    [JsonPropertyName("x"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool X { get; set; }

    /// <summary>Как эта запись выглядит здесь, если не так, как в общих данных (ещё не применена или здесь выражается иначе).</summary>
    [JsonPropertyName("l"), JsonConverter(typeof(RawJsonConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? L { get; set; }
    [JsonPropertyName("hl"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool HasL { get; set; }
    /// <summary>Пришла с другого устройства и здесь ещё не применена.</summary>
    [JsonPropertyName("p"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool P { get; set; }

    /// <summary>Что должно быть на устройстве, если его ничего не меняло; null — записи быть не должно.</summary>
    [JsonIgnore] public string? Expected => HasL ? L : X ? null : V;
    [JsonIgnore] public string? Shared => X ? null : V;

    /// <summary>Настоящие L, HasL и P, пока запись лежит на диске под видом неизвестной (<see cref="SyncState.ForDisk"/>).</summary>
    [JsonPropertyName("own"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public SyncItem? Own { get; set; }

    public void SetLocal(string? value)
    {
        HasL = value != Shared;
        L = HasL ? value : null;
    }

    public SyncItem Public() => new() { V = V, S = S, D = D, X = X };
}

/// <summary>Общие данные одного раздела (настройки, профиль, история) и что из чужих файлов уже прочитано.</summary>
public sealed class SyncState
{
    [JsonPropertyName("items")] public Dictionary<string, SyncItem> Items { get; set; } = new();
    /// <summary>Устройство → версия его файла, уже объединённая сюда.</summary>
    [JsonPropertyName("seen")] public Dictionary<string, string> Seen { get; set; } = new();

    [JsonIgnore] public bool IsNew { get; set; }

    /// <summary>Записи об удалённом хранятся полгода: устройство, молчавшее дольше, может вернуть удалённое.</summary>
    public static readonly TimeSpan KeepDeleted = TimeSpan.FromDays(180);

    /// <summary>Записи, пропажа которых здесь не значит «удалить везде» (значки чистит сама программа).</summary>
    private static bool KeepsWhenGone(string key) => key.StartsWith("f/tab-icons/", StringComparison.Ordinal);

    /// <summary>
    /// Настройка, у которой «не выбрана» — это null: записи тогда нет. Пропала здесь — её потеряла прежняя версия программы, запущенная на тех же
    /// данных: на других устройствах не удалять, а здесь применить заново. Появилась — это всегда выбор пользователя.
    /// </summary>
    public const string LateSetting = "ui/" + nameof(UiSettings.SpecialTabs);

    /// <summary>Папка профиля с настройками встроенной стартовой страницы (табло).</summary>
    public const string TabloDir = "tablo/";
    private static bool IsTablo(string key) => key.StartsWith("f/" + TabloDir, StringComparison.Ordinal);

    /// <summary>
    /// Табло с другого устройства здесь ещё не применено: записи не удаляли, а файла нет. Так бывает и без P —
    /// запись приняла версия программы, которая этих файлов не знала.
    /// </summary>
    private static bool TabloWaits(string key, SyncItem it) => it is { HasL: true, L: null, X: false } && IsTablo(key);

    /// <summary>
    /// Состояние для записи на диск. Прежнюю версию программы могут запустить на тех же данных: записи, которой она не знает, у неё нет,
    /// и она удалила бы её на всех устройствах. Поэтому такие записи лежат как неизвестные (раздел 6.6 протокола), а настоящие отметки — рядом,
    /// в поле, которое прежняя версия отбросит. Тогда здесь запись применится заново. У pname (<see cref="MainName"/>) отметок рядом нет: это поле
    /// версии 2.0.151–2.0.181 уже понимают, а саму запись — нет, и удалили бы её. После запуска она просто применяется ещё раз.
    /// </summary>
    public SyncState ForDisk()
    {
        if (!Items.Any(Hides)) return this;
        return new SyncState
        {
            Seen = Seen,
            Items = Items.ToDictionary(i => i.Key, i => !Hides(i) ? i.Value : new SyncItem
            {
                V = i.Value.V, S = i.Value.S, D = i.Value.D, HasL = true, P = true,
                Own = i.Key == MainName.Record ? null : new SyncItem { L = i.Value.L, HasL = i.Value.HasL, P = i.Value.P },
            }),
        };
    }

    private static bool Hides(KeyValuePair<string, SyncItem> i) =>
        (i.Key == LateSetting || i.Key.StartsWith(ProfileColor.Key, StringComparison.Ordinal) || i.Key == MainName.Record) && i.Value is { X: false, Expected: not null };

    /// <summary>Обратно после <see cref="ForDisk"/>.</summary>
    public SyncState FromDisk()
    {
        foreach (var it in Items.Values)
            if (it.Own is { } own) (it.L, it.HasL, it.P, it.Own) = (own.L, own.HasL, own.P, null);
        return this;
    }

    /// <summary>
    /// Находит, что изменилось на устройстве с прошлого раза. <paramref name="join"/> — первая синхронизация с уже
    /// заполненным облаком: здешнее считается самым старым, облачное главнее.
    /// </summary>
    public void Diff(IReadOnlyDictionary<string, string> local, long now, string device, bool join)
    {
        // Настройки табло каждое устройство один раз переносит из страницы (TabloPage): впервые появившиеся — самые старые (S = 0),
        // иначе устройство, которое обновили последним, затёрло бы ими настройки остальных. Нетронутое имя основного профиля (MainName) уступает набранному.
        foreach (var (key, value) in local)
        {
            if (!Items.TryGetValue(key, out var it))
            {
                Items[key] = new SyncItem { V = value, S = join || IsTablo(key) ? 0 : MainName.IsUntouched(key, local) ? 1 : now, D = device };
                continue;
            }
            if (value == it.Expected) continue;
            if (!it.X && value == it.V) { Settle(it); continue; }
            // Настройка появилась после обновления программы, а её значение уже ждало с другого устройства — это не правка.
            if (it is { P: true, HasL: true, L: null } && key != LateSetting && key.StartsWith("ui/", StringComparison.Ordinal)) { it.L = value; continue; }
            if (TabloWaits(key, it)) { it.L = value; it.P = true; continue; }
            Change(it, value, now, device);
        }
        foreach (var (key, it) in Items)
        {
            if (local.ContainsKey(key)) continue;
            if (TabloWaits(key, it)) it.P = true;
            if (it.Expected == null) continue;
            if (it.X) Settle(it);
            else if (key == LateSetting) { it.HasL = true; it.L = null; it.P = true; }
            else if (KeepsWhenGone(key)) { it.HasL = true; it.L = null; it.P = false; }
            else Change(it, null, now, device);
        }
    }

    /// <summary>Записи, которые Diff посчитал бы удалёнными.</summary>
    public IEnumerable<string> Missing(IReadOnlyDictionary<string, string> local) =>
        Items.Where(i => !i.Value.X && i.Value.Expected != null && !local.ContainsKey(i.Key)).Select(i => i.Key);

    private static void Settle(SyncItem it)
    {
        it.HasL = false;
        it.L = null;
        it.P = false;
    }

    public static void Change(SyncItem it, string? value, long now, string device)
    {
        (it.V, it.X, it.S, it.D) = (value, value == null, Math.Max(now, it.S + 1), device);
        Settle(it);
    }

    /// <summary>Добавляет записи другого устройства: где они новее — берутся они и ждут применения (P).</summary>
    public void Merge(IReadOnlyDictionary<string, SyncItem> other, long now)
    {
        var old = now - (long)KeepDeleted.TotalMilliseconds;
        foreach (var (key, r) in other)
        {
            if (!Items.TryGetValue(key, out var it))
            {
                if (r.X && r.S < old) continue;
                Items[key] = it = r.Public();
                if (!r.X) { it.HasL = true; it.P = true; }
                continue;
            }
            if (r.S < it.S || r.S == it.S && string.CompareOrdinal(r.D, it.D) <= 0) continue;
            var here = it.Expected;
            (it.V, it.S, it.D, it.X) = (r.V, r.S, r.D, r.X);
            it.SetLocal(here);
            it.P = it.HasL;
        }
        foreach (var key in Items.Where(i => i.Value.X && !i.Value.HasL && i.Value.S < old).Select(i => i.Key).ToList()) Items.Remove(key);
    }
}

/// <summary>Файл раздела в облаке.</summary>
public sealed class SyncDocument
{
    [JsonPropertyName("items")] public Dictionary<string, SyncItem> Items { get; set; } = new();
}

/// <summary>Главный файл устройства: пишется последним и говорит, какие версии остальных его файлов действуют.</summary>
public sealed class SyncManifest
{
    public int Format { get; set; } = 1;
    public string Name { get; set; } = "";
    public DateTime Utc { get; set; }
    /// <summary>Файл → версия (отпечаток содержимого).</summary>
    public Dictionary<string, string> Files { get; set; } = new();
    /// <summary>Сколько запросов это устройство сделало за месяц; null — старая версия.</summary>
    public RequestCounts? Requests { get; set; }
    /// <summary>Последний призыв синхронизироваться: у каждого нового — своё значение (время). Сравнивается только на равенство.</summary>
    public string? Call { get; set; }
}

/// <summary>Где в пачке лежит картинка или другой файл.</summary>
public sealed record BlobPlace(string Pack, int Offset, int Length);

/// <summary>Вкладки, открытые на другом устройстве.</summary>
public sealed class DeviceTabs
{
    /// <summary>Папка устройства в облаке.</summary>
    public string DeviceId { get; set; } = "";
    public string Device { get; set; } = "";
    public DateTime Utc { get; set; }
    public List<TabState> Tabs { get; set; } = new();
}
