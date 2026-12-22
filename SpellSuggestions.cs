using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace MyBrowser.Next;

/// <summary>
/// Варианты исправления слова из проверки орфографии Windows — той же, которой пользуется движок. Сам движок в событии
/// меню страницы отдаёт пункты «spellcheck» без подписей (варианты он ищет позже и в событие не дописывает).
/// </summary>
public static class SpellSuggestions
{
    private const int Max = 5;

    /// <summary>Варианты для слова с ошибкой; пусто — их нет или проверка орфографии недоступна.</summary>
    public static Task<List<string>> ForAsync(string word, IReadOnlyList<string> languages) => Task.Run(() =>
    {
        var result = new List<string>();
        var factory = (ISpellCheckerFactory)new SpellCheckerFactory();
        foreach (var language in languages.Prepend(CultureInfo.CurrentUICulture.Name).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (factory.IsSupported(language, out var supported) != 0 || supported == 0) continue;
            if (factory.CreateSpellChecker(language, out var checker) != 0) continue;
            // 1 (S_FALSE) — для этого языка слово написано верно, вариантов нет.
            if (checker.Suggest(word, out var found) != 0) continue;
            var one = new string[1];
            while (result.Count < Max && found.Next(1, one, 0) == 0)
                if (!string.IsNullOrEmpty(one[0]) && !result.Contains(one[0])) result.Add(one[0]);
        }
        return result;
    });

    [ComImport, Guid("7AB36653-1796-484B-BDFA-E74F1DB7C1DC")]
    private class SpellCheckerFactory;

    [ComImport, Guid("8E018A9D-2415-4677-BF08-794EA61F94BB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISpellCheckerFactory
    {
        [PreserveSig] int GetSupportedLanguages(out IEnumString languages);
        [PreserveSig] int IsSupported([MarshalAs(UnmanagedType.LPWStr)] string language, out int supported);
        [PreserveSig] int CreateSpellChecker([MarshalAs(UnmanagedType.LPWStr)] string language, out ISpellChecker checker);
    }

    [ComImport, Guid("B6FD0B71-E2BC-4653-8D05-F197E412770B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISpellChecker
    {
        [PreserveSig] int GetLanguageTag([MarshalAs(UnmanagedType.LPWStr)] out string language);
        [PreserveSig] int Check([MarshalAs(UnmanagedType.LPWStr)] string text, out nint errors);
        [PreserveSig] int Suggest([MarshalAs(UnmanagedType.LPWStr)] string word, out IEnumString suggestions);
    }
}
