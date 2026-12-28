namespace MyBrowser.UnitTests;

/// <summary>Особая вкладка: значок владельца, обводка и полоса помещаются и не ложатся друг на друга при любых настройках вида вкладок.</summary>
public class SpecialTabTests
{
    /// <summary>Толщина обводки на экране — не больше двух пикселей разметки (1,5 округляется до целых пикселей монитора).</summary>
    private const double Outline = 2;

    /// <summary>Внутри ли точка вкладки, если отступить от её скруглённого края на <paramref name="edge"/>.</summary>
    private static bool Inside(double x, double y, double w, double h, double radius, double edge)
    {
        const double eps = 0.06; // доли пикселя на глаз не видны
        if (x < edge - eps || y < edge - eps || x > w - edge + eps || y > h - edge + eps) return false;
        var r = Math.Min(radius, Math.Min(w, h) / 2);
        var (cx, cy) = (Math.Clamp(x, r, w - r), Math.Clamp(y, r, h - r));
        if (cx == x || cy == y) return true;
        return Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)) <= r - edge + eps;
    }

    private static IEnumerable<(double W, double H, double R, double Icon, bool Mask)> All()
    {
        foreach (var w in new double[] { 38, 48, 53, 54, 94, 214, 394 })
            for (var h = 26; h <= 41; h++)
                for (var r = 0; r <= 14; r++)
                    for (var icon = 12; icon <= 22; icon++)
                    {
                        yield return (w, h, r, icon, false);
                        yield return (w, h, r, icon, true);
                    }
    }

    [Fact]
    public void Значок_и_иконка_сайта_внутри_обводки()
    {
        foreach (var (w, h, r, icon, incognito) in All())
        {
            var look = SpecialTabLook.Of(w, h, r, icon, incognito);
            var at = $"ширина {w}, высота {h}, закругление {r}, иконка {icon}";
            var (left, top, size) = look.Badge;
            for (var a = 0; a < 360; a += 10)
            {
                var (x, y) = (left + size / 2 * (1 + Math.Cos(a * Math.PI / 180)), top + size / 2 * (1 + Math.Sin(a * Math.PI / 180)));
                Assert.True(Inside(x, y, w, h, r, Outline), "аватарка: " + at);
            }
            // У маски углы скруглены (2 из 24 поля) — точки дуг верхних углов, нижний край ещё круглее.
            var (ml, mt, m) = look.Mask;
            var (bl, bt, c) = (ml + m * SpecialTabLook.MaskLeft, mt + m * SpecialTabLook.MaskTop, m * 2 / 24);
            for (var a = 180; a <= 270; a += 10)
                Assert.True(Inside(bl + c + c * Math.Cos(a * Math.PI / 180), bt + c + c * Math.Sin(a * Math.PI / 180), w, h, r, Outline), "маска: " + at);
            Assert.True(bt + m * SpecialTabLook.MaskHeight <= h - Outline, "маска снизу: " + at);
            Assert.True(look.IconLeft + icon <= w - Outline, "иконка: " + at);
            Assert.True((h - icon) / 2 >= Outline, "иконка по высоте: " + at);
        }
    }

    [Fact]
    public void Значок_выглядывает_но_не_вылезает_справа_и_сверху_из_за_иконки()
    {
        foreach (var (w, h, r, icon, incognito) in All())
        {
            var look = SpecialTabLook.Of(w, h, r, icon, incognito);
            Assert.InRange(look.Peek, 6, 11);
            var mask = look.Mask.Size * SpecialTabLook.MaskWidth;
            // Видно от трети до двух третей значка: и заметно, и ясно, что он сзади.
            Assert.InRange(look.Peek / (incognito ? mask : look.Badge.Size), 0.33, 0.67);
            Assert.True(look.Badge.Left + look.Badge.Size <= look.IconLeft + icon);
            Assert.True(look.Badge.Size <= icon);
            Assert.True(look.Mask.Left + look.Mask.Size * SpecialTabLook.MaskLeft + mask <= look.IconLeft + icon);
        }
    }

    [Fact]
    public void Полоса_не_ложится_на_иконку_и_не_выходит_за_скругление()
    {
        foreach (var (w, h, r, icon, incognito) in All())
        {
            var look = SpecialTabLook.Of(w, h, r, icon, incognito);
            var (left, top, width, height) = look.Bar;
            var at = $"ширина {w}, высота {h}, закругление {r}, иконка {icon}";
            Assert.True(top >= (h + icon) / 2 - 0.01, "на иконке: " + at);
            Assert.True(top + height <= h + 0.01, at);
            Assert.True(width >= 10, "коротка: " + at);
            Assert.True(height >= 2, "тонка: " + at);
            Assert.True(Inside(left, top + height / 2, w, h, r, 0), "за скруглением: " + at);
            Assert.True(Inside(left + height / 2, top + height, w, h, r, 0), "низ за скруглением: " + at);
        }
    }

    [Fact]
    public void Особая_только_чужая_для_окна()
    {
        Assert.False(SpecialTabLook.IsSpecial(PageOwnerKind.OpenProfile, PageOwnerKind.OpenProfile));
        Assert.True(SpecialTabLook.IsSpecial(PageOwnerKind.Incognito, PageOwnerKind.OpenProfile));
        Assert.True(SpecialTabLook.IsSpecial(PageOwnerKind.OtherProfile, PageOwnerKind.OpenProfile));
        Assert.False(SpecialTabLook.IsSpecial(PageOwnerKind.OtherProfile, PageOwnerKind.OtherProfile)); // своё окно этого профиля
        Assert.False(SpecialTabLook.IsSpecial(PageOwnerKind.Incognito, PageOwnerKind.Incognito));
    }

    // ───────────────────────────── синхронизация настройки ─────────────────────────────

    private const string Key = SyncState.LateSetting;
    private const string Bar = "\"Bar\"", Frame = "\"Outline\"";
    private static readonly Dictionary<string, string> None = [];

    private static SyncState Chosen(string value)
    {
        var state = new SyncState();
        state.Diff(new Dictionary<string, string> { [Key] = value }, 10, "a", false);
        return state;
    }

    private static SyncState ReadBack(SyncState state, bool old)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(state.ForDisk());
        var read = System.Text.Json.JsonSerializer.Deserialize<SyncState>(json)!;
        if (old) foreach (var i in read.Items.Values) i.Own = null; // этого поля прежняя версия не знает
        return old ? read : read.FromDisk();
    }

    [Fact]
    public void Не_выбрана_записи_нет_а_имя_ключа_прежнее()
    {
        Assert.Equal("ui/SpecialTabs", Key);
        Assert.Null(new UiSettings().SpecialTabs);
    }

    [Fact]
    public void Прежняя_версия_на_тех_же_данных_не_удаляет_и_выбор_возвращается()
    {
        var old = ReadBack(Chosen(Bar), old: true);
        old.Diff(None, 20, "a", false);
        Assert.False(old.Items[Key].X);
        Assert.Equal((Bar, 10L), (old.Items[Key].V, old.Items[Key].S));
        // Снова новая версия: настройка в config.json потеряна.
        var state = ReadBack(old, old: false);
        state.Diff(None, 30, "a", false);
        Assert.True(state.Items[Key] is { P: true, X: false, V: Bar, S: 10 });
    }

    [Fact]
    public void Потеряна_без_прохода_синхронизации_тоже_возвращается()
    {
        var state = ReadBack(Chosen(Bar), old: false);
        state.Diff(None, 30, "a", false);
        Assert.True(state.Items[Key] is { P: true, X: false, V: Bar, S: 10 });
    }

    [Fact]
    public void Выбор_пользователя_сильнее_ждущего_значения()
    {
        var state = new SyncState();
        state.Merge(Chosen(Bar).Items, 20);
        Assert.True(state.Items[Key].P);
        state.Diff(new Dictionary<string, string> { [Key] = Frame }, 30, "b", false);
        Assert.True(state.Items[Key] is { P: false, HasL: false, V: Frame, S: 30, D: "b" });
    }
}
