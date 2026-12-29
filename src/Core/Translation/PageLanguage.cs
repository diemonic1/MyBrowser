using System.Globalization;
using System.Runtime.InteropServices;

namespace MyBrowser;

/// <summary>
/// The language of a text is determined by Windows itself (Extended Linguistic Services, elscore.dll), without network: page text goes
/// nowhere until the person presses "Translate". Language codes are short ("en", "ru"), for Chinese "zh".
/// </summary>
public static class PageLanguage
{
    /// <summary>System language: we translate into it by default and do not offer to translate pages in it.</summary>
    public static string Own { get; } = Short(CultureInfo.CurrentUICulture.Name) is { Length: > 1 } s && s != "iv" ? s : "ru";

    /// <summary>«en-US» → «en», «iw» → «he», «nb» → «no».</summary>
    public static string Short(string? tag)
    {
        var s = (tag ?? "").Trim().ToLowerInvariant();
        var cut = s.IndexOfAny(['-', '_', ',', ' ']);
        if (cut >= 0) s = s[..cut];
        return s switch { "iw" => "he", "nb" or "nn" => "no", "in" => "id", _ => s };
    }

    /// <summary>
    /// Page language by pieces of its text (the longest lines), or null if there is little text or it is already in
    /// <paramref name="own"/>. Each piece "votes" with its length: on a Russian site with English inserts translation is not
    /// offered. The page's lang attribute is trusted only when in doubt: on many sites it is wrong.
    /// </summary>
    public static string? Foreign(IReadOnlyList<string> chunks, string? htmlLang, string own)
    {
        var letters = chunks.Sum(c => c.Count(char.IsLetter));
        if (letters < 40) return null;
        var votes = new Dictionary<string, int>();
        var counted = 0;
        foreach (var chunk in chunks)
        {
            var weight = chunk.Count(char.IsLetter);
            if (weight < 15 || Detect(chunk) is not { } lang) continue;
            votes[lang] = votes.GetValueOrDefault(lang) + weight;
            counted += weight;
        }
        var whole = Detect(string.Join(". ", chunks));
        var declared = Short(htmlLang);
        if (counted > 0 && votes.GetValueOrDefault(own) >= counted * 0.4) return null;
        var best = votes.Count > 0 ? votes.MaxBy(v => v.Value).Key : whole;
        if (best == null) return declared.Length > 0 && declared != own ? declared : null;
        // The votes of the pieces and the whole text disagree: what the page itself confirms decides.
        if (whole != null && whole != best && whole == declared) best = whole;
        return best == own ? null : best;
    }

    /// <summary>The most likely language of a text, or null.</summary>
    public static string? Detect(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            var s = Short(Recognize(text));
            // Windows often takes Ukrainian and Belarusian for Russian; they have letters of their own.
            if (s is "ru" or "uk" or "be" or "bg")
            {
                var letters = text.Count(char.IsLetter);
                if (text.Count(c => "ўЎ".Contains(c)) * 200 > letters) return "be";
                if (text.Count(c => "іїєґІЇЄҐ".Contains(c)) * 50 > letters) return "uk";
            }
            return s.Length > 0 ? s : null;
        }
        catch (Exception ex) { Journal.Log(ex); return null; }
    }

    // ───────────────────────────── elscore.dll ─────────────────────────────

    private static readonly Guid DetectionService = new("CF7E00B1-909B-4D95-A8F4-611F7C377702");
    private static readonly object Gate = new();
    private static IntPtr _service;

    private static string? Recognize(string text)
    {
        lock (Gate)
        {
            if (_service == IntPtr.Zero)
            {
                var id = Marshal.AllocHGlobal(16);
                try
                {
                    Marshal.StructureToPtr(DetectionService, id, false);
                    var options = new EnumOptions { Size = Marshal.SizeOf<EnumOptions>(), Guid = id };
                    Marshal.ThrowExceptionForHR(MappingGetServices(ref options, out var services, out var count));
                    if (count == 0) return null;
                    _service = services; // one for the whole program, not freed
                }
                finally { Marshal.FreeHGlobal(id); }
            }
            var bag = new PropertyBag { Size = Marshal.SizeOf<PropertyBag>() };
            Marshal.ThrowExceptionForHR(MappingRecognizeText(_service, text, text.Length, 0, IntPtr.Zero, ref bag));
            try
            {
                if (bag.RangesCount == 0 || bag.Ranges == IntPtr.Zero) return null;
                var range = Marshal.PtrToStructure<DataRange>(bag.Ranges);
                // A list of languages separated by the null character, the first is the most likely.
                return range.Data == IntPtr.Zero ? null : Marshal.PtrToStringUni(range.Data);
            }
            finally { MappingFreePropertyBag(ref bag); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumOptions
    {
        public nint Size;
        public IntPtr Category, InputLanguage, OutputLanguage, InputScript, OutputScript, InputContentType, OutputContentType, Guid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyBag
    {
        public nint Size;
        public IntPtr Ranges;
        public uint RangesCount;
        public IntPtr ServiceData;
        public uint ServiceDataSize;
        public IntPtr CallerData;
        public uint CallerDataSize;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataRange
    {
        public uint Start, End;
        public IntPtr Description;
        public uint DescriptionLength;
        public IntPtr Data;
        public uint DataSize;
        public IntPtr ContentType;
    }

    [DllImport("elscore.dll")]
    private static extern int MappingGetServices(ref EnumOptions options, out IntPtr services, out uint count);

    [DllImport("elscore.dll", CharSet = CharSet.Unicode)]
    private static extern int MappingRecognizeText(IntPtr service, string text, int length, int index, IntPtr options, ref PropertyBag bag);

    [DllImport("elscore.dll")]
    private static extern int MappingFreePropertyBag(ref PropertyBag bag);
}
