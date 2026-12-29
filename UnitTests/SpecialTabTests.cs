namespace MyBrowser.UnitTests;

/// <summary>Special tab: the owner's icon, outline and stripe fit and do not overlap under any tab look settings.</summary>
public class SpecialTabTests
{
    /// <summary>The outline thickness on screen is no more than two layout pixels (1.5 is rounded to whole monitor pixels).</summary>
    private const double Outline = 2;

    /// <summary>Whether the point is inside the tab, stepping <paramref name="edge"/> in from its rounded edge.</summary>
    private static bool Inside(double x, double y, double w, double h, double radius, double edge)
    {
        const double eps = 0.06; // fractions of a pixel are invisible to the eye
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
    public void Badge_and_site_icon_are_inside_the_outline()
    {
        foreach (var (w, h, r, icon, incognito) in All())
        {
            var look = SpecialTabLook.Of(w, h, r, icon, incognito);
            var at = $"width {w}, height {h}, rounding {r}, icon {icon}";
            var (left, top, size) = look.Badge;
            for (var a = 0; a < 360; a += 10)
            {
                var (x, y) = (left + size / 2 * (1 + Math.Cos(a * Math.PI / 180)), top + size / 2 * (1 + Math.Sin(a * Math.PI / 180)));
                Assert.True(Inside(x, y, w, h, r, Outline), "avatar: " + at);
            }
            // The mask's corners are rounded — points of the arcs of the upper corners; downwards it narrows.
            var (ml, mt, m) = look.Mask;
            var (bl, bt, c) = (ml + m * SpecialTabLook.MaskLeft, mt + m * SpecialTabLook.MaskTop, m * SpecialTabLook.MaskCorner);
            for (var a = 180; a <= 270; a += 10)
                Assert.True(Inside(bl + c + c * Math.Cos(a * Math.PI / 180), bt + c + c * Math.Sin(a * Math.PI / 180), w, h, r, Outline), "mask: " + at);
            Assert.True(bt + m * SpecialTabLook.MaskHeight <= h - Outline, "mask bottom: " + at);
            Assert.True(look.IconLeft + icon <= w - Outline, "icon: " + at);
            Assert.True((h - icon) / 2 >= Outline, "icon by height: " + at);
        }
    }

    [Fact]
    public void Badge_peeks_out_but_does_not_stick_out_on_the_right_and_top_from_behind_the_icon()
    {
        foreach (var (w, h, r, icon, incognito) in All())
        {
            var look = SpecialTabLook.Of(w, h, r, icon, incognito);
            Assert.InRange(look.Peek, 6, 11);
            var mask = look.Mask.Size * SpecialTabLook.MaskWidth;
            // From a third to two thirds of the badge is seen: both noticeable and clearly behind.
            Assert.InRange(look.Peek / (incognito ? mask : look.Badge.Size), 0.33, 0.7);
            Assert.True(look.Badge.Left + look.Badge.Size <= look.IconLeft + icon);
            Assert.True(look.Badge.Size <= icon);
            Assert.True(look.Mask.Left + look.Mask.Size * SpecialTabLook.MaskLeft + mask <= look.IconLeft + icon);
        }
    }

    [Fact]
    public void Stripe_does_not_lie_on_the_icon_and_does_not_go_beyond_the_rounding()
    {
        foreach (var (w, h, r, icon, incognito) in All())
        {
            var look = SpecialTabLook.Of(w, h, r, icon, incognito);
            var (left, top, width, height) = look.Bar;
            var at = $"width {w}, height {h}, rounding {r}, icon {icon}";
            Assert.True(top >= (h + icon) / 2 - 0.01, "on the icon: " + at);
            Assert.True(top + height <= h + 0.01, at);
            Assert.True(width >= 10, "short: " + at);
            Assert.True(height >= 2, "thin: " + at);
            Assert.True(Inside(left, top + height / 2, w, h, r, 0), "beyond the rounding: " + at);
            Assert.True(Inside(left + height / 2, top + height, w, h, r, 0), "bottom beyond the rounding: " + at);
        }
    }

    [Fact]
    public void Only_a_foreign_one_for_the_window_is_special()
    {
        Assert.False(SpecialTabLook.IsSpecial(PageOwnerKind.OpenProfile, PageOwnerKind.OpenProfile));
        Assert.True(SpecialTabLook.IsSpecial(PageOwnerKind.Incognito, PageOwnerKind.OpenProfile));
        Assert.True(SpecialTabLook.IsSpecial(PageOwnerKind.OtherProfile, PageOwnerKind.OpenProfile));
        Assert.False(SpecialTabLook.IsSpecial(PageOwnerKind.OtherProfile, PageOwnerKind.OtherProfile)); // this profile's own window
        Assert.False(SpecialTabLook.IsSpecial(PageOwnerKind.Incognito, PageOwnerKind.Incognito));
    }

    // ───────────────────────────── sync of the setting ─────────────────────────────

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
        if (old) foreach (var i in read.Items.Values) i.Own = null; // the previous version does not know this field
        return old ? read : read.FromDisk();
    }

    [Fact]
    public void Not_chosen_means_no_record_and_the_key_name_is_the_former_one()
    {
        Assert.Equal("ui/SpecialTabs", Key);
        Assert.Null(new UiSettings().SpecialTabs);
    }

    [Fact]
    public void Previous_version_on_the_same_data_does_not_delete_and_the_choice_comes_back()
    {
        var old = ReadBack(Chosen(Bar), old: true);
        old.Diff(None, 20, "a", false);
        Assert.False(old.Items[Key].X);
        Assert.Equal((Bar, 10L), (old.Items[Key].V, old.Items[Key].S));
        // The new version again: the setting in config.json is lost.
        var state = ReadBack(old, old: false);
        state.Diff(None, 30, "a", false);
        Assert.True(state.Items[Key] is { P: true, X: false, V: Bar, S: 10 });
    }

    [Fact]
    public void Lost_without_a_sync_pass_comes_back_too()
    {
        var state = ReadBack(Chosen(Bar), old: false);
        state.Diff(None, 30, "a", false);
        Assert.True(state.Items[Key] is { P: true, X: false, V: Bar, S: 10 });
    }

    [Fact]
    public void User_choice_is_stronger_than_a_waiting_value()
    {
        var state = new SyncState();
        state.Merge(Chosen(Bar).Items, 20);
        Assert.True(state.Items[Key].P);
        state.Diff(new Dictionary<string, string> { [Key] = Frame }, 30, "b", false);
        Assert.True(state.Items[Key] is { P: false, HasL: false, V: Frame, S: 30, D: "b" });
    }
}
