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
//   --exit                 Штатно закрыть запущенную программу (страницы успевают сохранить данные). См. Program.cs.
//   --export путь          Сохранить все данные в архив. --import путь — загрузить их из архива. См. DataTransfer.cs.
//
// Работает одна копия программы: повторный запуск с этими аргументами передаёт их уже запущенной копии
// (через именованный канал, Program.SendToRunning) и сразу выходит. Обработка — MainWindow.HandleLaunch.

/// <summary>Разобранные аргументы запуска (описание — в начале LaunchOptions.cs; как LaunchOptions WPF-версии).</summary>
public sealed record LaunchOptions(int? Monitor, bool PerMonitor, bool NewWindow)
{
    public static LaunchOptions Parse(IReadOnlyList<string> args)
    {
        int? monitor = null;
        bool perMonitor = false, newWindow = false;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i].Trim();
            var lower = a.ToLowerInvariant();
            if (lower == "--window-per-monitor") perMonitor = true;
            else if (lower == "--new-window") newWindow = true;
            else if (lower == "--monitor" && i + 1 < args.Count) monitor = ParseMonitor(args[++i]);
            else if (lower.StartsWith("--monitor=")) monitor = ParseMonitor(a["--monitor=".Length..]);
        }
        return new LaunchOptions(monitor, perMonitor, newWindow);
    }

    private static int? ParseMonitor(string value)
    {
        value = value.Trim().ToLowerInvariant();
        if (value is "primary" or "main" or "основной") return 0;
        return int.TryParse(value, out var n) && n >= 0 ? n : null;
    }

    /// <summary>Есть что передать уже запущенной копии (иначе ей хватает сигнала «покажись»).</summary>
    public bool HasWindowRequest => Monitor != null || PerMonitor || NewWindow;

    /// <summary>Окно нужно показать сразу, даже при «Запускаться свёрнутым в трей».</summary>
    public bool ForcesShow => Monitor != null || PerMonitor;

    /// <summary>Аргументы этого запуска.</summary>
    public static LaunchOptions Current { get; } = Parse(Environment.GetCommandLineArgs().Skip(1).ToList());
}
