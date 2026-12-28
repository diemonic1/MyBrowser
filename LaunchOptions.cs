namespace MyBrowser.Next;

// ───────────────────────────── АРГУМЕНТЫ ЗАПУСКА MyBrowser.exe ─────────────────────────────
//
//   --monitor N            Открыть окно браузера на мониторе N. Мониторы нумеруются слева направо: 1 — самый левый
//                          (так же, как в настройках «Где открывать окно браузера»). «--monitor primary» или «0» — основной.
//                          Окно показывается сразу, даже если включено «Запускаться свёрнутым в трей».
//                          Программа уже запущена — её окно переезжает на этот монитор.
//   --window-per-monitor   По одному окну браузера на каждом мониторе: основное — на основном мониторе, на остальных —
//                          дополнительные окна. Программа уже запущена — окна добавляются только туда, где их нет.
//   --new-window           Ещё одно окно браузера (пункт «Новое окно» у значка на панели задач). Вместе с
//                          --monitor N — новое окно на мониторе N.
//   --window [N] [адрес…]  Окно браузера на мониторе N с этими адресами во вкладках; без адресов — пустое (стартовая страница).
//                          Повторяется сколько угодно раз — так описывается своя раскладка окон:
//                          MyBrowser.exe --window 1 https://ya.ru --window 2
//   --on-monitor N адрес…  Адреса — вкладками в том окне браузера, которое уже есть на мониторе N (свёрнутое разворачивается);
//                          окна там нет — открывается новое. На экране — последний адрес. Повторяется и сочетается с --window.
//   адрес…                 Просто адреса — открыть их вкладками (вместе с --monitor N — в окне на мониторе N,
//                          с --new-window — в новом окне).
//   файл.html              Страница с диска (.html, .htm) — так же, как адрес.
//   --open адрес|файл      Так программу запускает Windows, когда MyBrowser — браузер по умолчанию (DefaultBrowser.cs): открывается только
//                          этот адрес, всё после него не читается — чужая ссылка не может подсунуть программе свои аргументы.
//   --exit                 Штатно закрыть запущенную программу (страницы успевают сохранить данные). См. Program.cs.
//   --restart              Подождать, пока закроется запущенная копия, и запуститься (так программа перезапускает себя сама). См. Program.cs.
//   --export путь          Сохранить все данные в архив. --import путь — загрузить их из архива. См. DataTransfer.cs.
//
// Описание для пользователя с примерами — docs/LAUNCH.md: новые аргументы дописывать и туда.
//
// Работает одна копия программы: повторный запуск с этими аргументами передаёт их уже запущенной копии
// (через именованный канал, Program.SendToRunning) и сразу выходит. Обработка — MainWindow.HandleLaunch.

/// <summary>Одно окно раскладки «--window» или «--on-monitor»: монитор (null — не указан) и адреса его вкладок (пусто — стартовая страница).</summary>
/// <param name="Existing">«--on-monitor»: взять окно, которое уже есть на этом мониторе, а новое — только если его нет.</param>
public sealed record LaunchWindow(int? Monitor, IReadOnlyList<string> Urls, bool Existing = false);

/// <summary>Разобранные аргументы запуска (описание — в начале LaunchOptions.cs; как LaunchOptions WPF-версии).</summary>
public sealed record LaunchOptions(int? Monitor, bool PerMonitor, bool NewWindow)
{
    /// <summary>Адреса без «--window»: вкладки в обычном окне.</summary>
    public IReadOnlyList<string> Urls { get; init; } = [];

    /// <summary>Раскладка окон («--window» и «--on-monitor»), по порядку; пусто — раскладку не просили.</summary>
    public IReadOnlyList<LaunchWindow> Windows { get; init; } = [];

    /// <summary>
    /// Какое окно раскладки займёт основное окно браузера: первое с адресами. Программа уже запущена и вся в трее — в основном есть
    /// свои вкладки, и окна, которые просили пустыми, останутся пустыми. Все пустые — самое первое.
    /// </summary>
    public LaunchWindow? MainWindow => Windows.FirstOrDefault(w => w.Urls.Count > 0) ?? Windows.FirstOrDefault();

    public static LaunchOptions Parse(IReadOnlyList<string> args)
    {
        int? monitor = null;
        bool perMonitor = false, newWindow = false;
        var urls = new List<string>();
        var windows = new List<LaunchWindow>();
        var target = urls; // куда идут адреса: до первого «--window» — общие, дальше — в последнее окно
        void AddWindow(int? on, bool existing) => windows.Add(new LaunchWindow(on, target = new List<string>(), existing));
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i].Trim();
            var lower = a.ToLowerInvariant();
            if (lower == "--window-per-monitor") perMonitor = true;
            else if (lower == "--new-window") newWindow = true;
            else if (lower == "--monitor" && i + 1 < args.Count) monitor = ParseMonitor(args[++i]);
            else if (lower.StartsWith("--monitor=")) monitor = ParseMonitor(a["--monitor=".Length..]);
            else if (lower is "--window" or "--on-monitor")
            {
                // Номер монитора можно не указывать: тогда дальше сразу адрес или следующий аргумент.
                var on = i + 1 < args.Count ? ParseMonitor(args[i + 1]) : null;
                if (on != null) i++;
                AddWindow(on, existing: lower == "--on-monitor");
            }
            else if (lower.StartsWith("--window=")) AddWindow(ParseMonitor(a["--window=".Length..]), existing: false);
            else if (lower.StartsWith("--on-monitor=")) AddWindow(ParseMonitor(a["--on-monitor=".Length..]), existing: true);
            else if (!a.StartsWith('-') && AddressOf(a) is { } url) target.Add(url);
        }
        // «--monitor 1 адрес --window 2»: то, что до первого «--window», — тоже окно раскладки.
        if (windows.Count > 0 && (monitor != null || urls.Count > 0))
        {
            windows.Insert(0, new LaunchWindow(monitor, urls));
            (monitor, urls) = (null, []);
        }
        return new LaunchOptions(monitor, perMonitor, newWindow) { Urls = urls, Windows = windows };
    }

    /// <summary>
    /// Аргументы до разбора: «--open» — только один адрес, файлы страниц — полным путём (запущенная копия работает в другой папке).
    /// </summary>
    public static string[] Clean(IReadOnlyList<string> args)
    {
        if (args.Count > 0 && args[0].Equals("--open", StringComparison.OrdinalIgnoreCase))
            args = args.Skip(1).Take(1).Where(a => !a.TrimStart().StartsWith('-')).ToList();
        return args.Select(a => PagePath(a) ?? a).ToArray();
    }

    /// <summary>Полный путь к файлу страницы на диске; null — это не он.</summary>
    private static string? PagePath(string arg)
    {
        try
        {
            if (UrlUtil.IsFile(arg) && Uri.TryCreate(arg.Trim(), UriKind.Absolute, out var u)) arg = u.LocalPath;
            return Path.GetExtension(arg).ToLowerInvariant() is ".html" or ".htm" && File.Exists(arg) ? Path.GetFullPath(arg) : null;
        }
        catch { return null; } // не путь
    }

    private static string? AddressOf(string arg)
    {
        if (PagePath(arg) is { } path) return new Uri(path).AbsoluteUri;
        // Готовый адрес — как есть: разбор через ToString раскодировал бы в нём часть символов.
        if (Uri.TryCreate(arg, UriKind.Absolute, out var u) && u.Scheme is ("http" or "https")) return u.AbsoluteUri;
        return UrlUtil.TryNormalizeSite(arg);
    }

    private static int? ParseMonitor(string value)
    {
        value = value.Trim().ToLowerInvariant();
        if (value is "primary" or "main" or "основной") return 0;
        return int.TryParse(value, out var n) && n >= 0 ? n : null;
    }

    /// <summary>Есть что передать уже запущенной копии (иначе ей хватает сигнала «покажись»).</summary>
    public bool HasWindowRequest => Monitor != null || PerMonitor || NewWindow || Urls.Count > 0 || Windows.Count > 0;

    /// <summary>Окно нужно показать сразу, даже при «Запускаться свёрнутым в трей».</summary>
    public bool ForcesShow => Monitor != null || PerMonitor || Urls.Count > 0 || Windows.Count > 0;

    /// <summary>Аргументы этого запуска.</summary>
    public static LaunchOptions Current { get; } = Parse(Clean(Environment.GetCommandLineArgs().Skip(1).ToList()));

    /// <summary>
    /// Этот запуск возвращает прошлые окна и вкладки. Со своими аргументами — нет: открывается только то, что просили.
    /// Ссылка от Windows («--open») и пункт «Новое окно» на панели задач — обычный запуск, пользователь аргументов не писал.
    /// </summary>
    public static bool RestoresSession { get; } = !Current.ForcesShow
        || Environment.GetCommandLineArgs().ElementAtOrDefault(1)?.Equals("--open", StringComparison.OrdinalIgnoreCase) == true;
}
