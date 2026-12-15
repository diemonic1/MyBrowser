using System.Windows.Input;

namespace MyBrowser;

/// <summary>Сочетание клавиш из настроек, например «Alt+S».</summary>
public readonly record struct Hotkey(ModifierKeys Modifiers, Key Key)
{
    public const string DefaultProfileSwitch = UiSettings.DefaultProfileHotkey;

    public static Hotkey? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var mods = ModifierKeys.None;
        Key? key = null;
        foreach (var part in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl": mods |= ModifierKeys.Control; break;
                case "alt": mods |= ModifierKeys.Alt; break;
                case "shift": mods |= ModifierKeys.Shift; break;
                case "win": mods |= ModifierKeys.Windows; break;
                default:
                    if (Enum.TryParse<Key>(part.Length == 1 && char.IsDigit(part[0]) ? "D" + part : part, true, out var k)) key = k;
                    break;
            }
        }
        return key is { } kk && mods != ModifierKeys.None ? new Hotkey(mods, kk) : null;
    }

    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(KeyName(Key));
        return string.Join("+", parts);
    }

    public static string KeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(),
        _ => key.ToString(),
    };

    /// <summary>Сочетание из нажатия клавиши в WPF (Alt+буква приходит как Key.System).</summary>
    public static Hotkey? FromEvent(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin or Key.None or Key.ImeProcessed) return null;
        var mods = Keyboard.Modifiers;
        return mods == ModifierKeys.None ? null : new Hotkey(mods, key);
    }

    /// <summary>Сочетание из сообщения страницы: «модификаторы|код клавиши» (KeyboardEvent.code, например KeyS).</summary>
    public static Hotkey? FromPage(bool ctrl, bool alt, bool shift, string code)
    {
        var mods = (ctrl ? ModifierKeys.Control : 0) | (alt ? ModifierKeys.Alt : 0) | (shift ? ModifierKeys.Shift : 0);
        Key? key = null;
        if (code.StartsWith("Key") && code.Length == 4 && Enum.TryParse<Key>(code[3..], out var k)) key = k;
        else if (code.StartsWith("Digit") && code.Length == 6) key = Key.D0 + (code[5] - '0');
        else if (code.StartsWith('F') && int.TryParse(code[1..], out var f) && f is >= 1 and <= 12) key = Key.F1 + (f - 1);
        return key is { } kk && mods != ModifierKeys.None ? new Hotkey(mods, kk) : null;
    }
}
