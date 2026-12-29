namespace MyBrowser;

/// <summary>Чем выделена особая вкладка (инкогнито или другого профиля) — цветом её владельца.</summary>
public enum SpecialTabStyle { Outline, Bar }

/// <summary>
/// Размеры особой вкладки: из-за иконки сайта слева выглядывает значок владельца, вокруг вкладки — обводка или под ней — полоса.
/// Отсчёт — от левого верхнего угла самой вкладки (подсветки открытой), в пикселях разметки. Проверено тестами (SpecialTabTests) при всех
/// размерах из настроек: ничего не вылезает за вкладку и не ложится друг на друга.
/// </summary>
public sealed class SpecialTabLook
{
    /// <summary>Уже этого вкладка сжата до одной иконки: крестику и названию места нет.</summary>
    public const double NarrowWidth = 54;
    /// <summary>Толщина обводки; на экране — до 2 (округление до целых пикселей монитора).</summary>
    public const double OutlineWidth = 1.5;
    /// <summary>Просвет между значком и иконкой сайта: они не сливаются, даже если одного цвета.</summary>
    public const double Gap = 1.5;
    /// <summary>Скругление просвета у углов иконки.</summary>
    public const double GapRadius = 4;
    private const double Edge = 3, MaskField = 20;

    /// <summary>Доли поля 24×24, в которых нарисована маска (IncognitoMask).</summary>
    public const double MaskLeft = 2.71 / 24, MaskWidth = 18.58 / 24, MaskTop = 2 / 24d, MaskHeight = 20 / 24d;
    /// <summary>Скругление верхних углов маски.</summary>
    public const double MaskCorner = 2 / 24d;

    /// <summary>Где начинается иконка сайта (она стоит посередине высоты).</summary>
    public double IconLeft { get; private init; }
    /// <summary>Сколько значка видно слева от иконки.</summary>
    public double Peek { get; private init; }
    /// <summary>Круглая аватарка.</summary>
    public (double Left, double Top, double Size) Badge { get; private init; }
    /// <summary>Поле маски: сама маска занимает в нём не всё.</summary>
    public (double Left, double Top, double Size) Mask { get; private init; }
    public (double Left, double Top, double Width, double Height) Bar { get; private init; }

    /// <param name="width">Ширина вкладки без промежутков между соседними.</param>
    /// <param name="icon">Размер иконки сайта.</param>
    /// <param name="mask">Инкогнито. Маска видна больше аватарки: по одному краю её не узнать, нужен глаз и вырез посередине.</param>
    public static SpecialTabLook Of(double width, double height, double radius, double icon, bool mask)
    {
        var step = mask ? 12 : Math.Clamp(Math.Round(icon * 0.6), 8, 10);
        step = Math.Min(step, width - 2 - Edge - icon); // сжатая вкладка с большой иконкой
        // На низкой вкладке с большими иконками круг упёрся бы в скруглённую обводку.
        var badge = Math.Min(icon, height - 6);

        var free = (height - icon) / 2;
        var bar = Math.Clamp(free, 1, 3);
        var under = free >= 4 ? 1 : 0;
        var r = Math.Min(Math.Max(0, radius), height / 2);
        // Насколько скругление отходит от бока вкладки на высоте y от её низа; у самой полосы концы тоже круглые.
        double Curve(double y) => y >= r ? 0 : r - Math.Sqrt(r * r - (r - y) * (r - y));
        var inset = Math.Max(2, Math.Max(Curve(under + bar / 2), Curve(under) - bar / 2) + 1);
        // Маска высокая: на сильно скруглённой вкладке её верхний угол вышел бы за обводку — тогда она чуть правее.
        var (corner, top) = (MaskField * MaskCorner, height / 2 - MaskField * (MaskTop + MaskHeight / 2) + MaskField * MaskTop);
        var (reach, rise) = (r - 2 - corner, r - top - corner);
        var maskLeft = rise > 0 && reach > rise ? Math.Max(Edge, r - corner - Math.Sqrt(reach * reach - rise * rise)) : Edge;
        return new SpecialTabLook
        {
            IconLeft = Edge + step,
            Peek = step - Gap,
            Badge = (Edge, (height - badge) / 2, badge),
            Mask = (maskLeft - MaskField * MaskLeft, height / 2 - MaskField * (MaskTop + MaskHeight / 2), MaskField),
            Bar = (inset, height - under - bar, Math.Max(0, width - 2 * inset), bar),
        };
    }

    /// <summary>Выделять ли вкладку в этом окне: в окне инкогнито и в окне другого профиля свои вкладки обычные (чужих там не бывает — <see cref="TabMoves"/>).</summary>
    public static bool IsSpecial(PageOwnerKind tab, PageOwnerKind window) => tab != PageOwnerKind.OpenProfile && tab != window;
}
