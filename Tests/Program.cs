using System.Diagnostics;
using System.Text;
using MyBrowser.Tests;

// Проверяет все внешние сервисы, к которым привязана программа, настоящими запросами. Код выхода: 0 — всё работает, 1 — есть сбои,
// 2 — сбоев нет, но что-то проверить не удалось (сайт попросил капчу).
Console.OutputEncoding = Encoding.UTF8;
Console.WriteLine($"Проверка внешних сервисов MyBrowser (Windows), {DateTime.Now:dd.MM.yyyy HH:mm}");
Console.WriteLine();

var results = await Task.WhenAll(Checks.All.Select(RunAsync));
string? group = null;
foreach (var r in results)
{
    if (r.Check.Group != group) Console.WriteLine((group == null ? "" : Environment.NewLine) + (group = r.Check.Group));
    var (mark, color) = r.State switch
    {
        State.Works => ("[  OK  ]", ConsoleColor.Green),
        State.Broken => ("[ СБОЙ ]", ConsoleColor.Red),
        _ => ("[  ??  ]", ConsoleColor.Yellow),
    };
    Console.Write("  ");
    Paint(mark, color);
    Console.WriteLine($" {r.Check.Name}{(r.State == State.Works ? $" — {r.Text}" : "")} ({r.Seconds:0.0} с)");
    if (r.State == State.Works) continue;
    Console.WriteLine($"           Почему:         {r.Text}");
    Console.WriteLine($"           Чего не будет:  {r.Check.Loss}");
    Console.WriteLine($"           Где в коде:     {r.Check.Code}");
}

var broken = results.Where(r => r.State == State.Broken).ToList();
var unknown = results.Where(r => r.State == State.Unknown).ToList();
Console.WriteLine();
if (broken.Count == results.Length && broken.All(r => r.Network))
    Paint("ИТОГ: не ответил ни один сервис — похоже, нет интернета или мешает VPN/прокси.", ConsoleColor.Red);
else if (broken.Count > 0)
    Paint($"ИТОГ: работает {results.Length - broken.Count - unknown.Count} из {results.Length}. Отвалились: {Names(broken)}.", ConsoleColor.Red);
else if (unknown.Count == 0)
    Paint($"ИТОГ: все {results.Length} проверок прошли.", ConsoleColor.Green);
if (unknown.Count > 0)
    Paint($"{(broken.Count > 0 ? Environment.NewLine : "ИТОГ: сбоев нет. ")}Не удалось проверить: {Names(unknown)}.", ConsoleColor.Yellow);
Console.WriteLine();
return broken.Count > 0 ? 1 : unknown.Count > 0 ? 2 : 0;

static string Names(List<Result> list) => string.Join(", ", list.Select(r => r.Check.Name));

static void Paint(string text, ConsoleColor color)
{
    Console.ForegroundColor = color;
    Console.Write(text);
    Console.ResetColor();
}

static async Task<Result> RunAsync(Check check)
{
    var time = Stopwatch.StartNew();
    for (var attempt = 1; ; attempt++)
    {
        try { return new(check, State.Works, await check.Run().WaitAsync(TimeSpan.FromSeconds(30)), false, time.Elapsed.TotalSeconds); }
        catch (CannotTell ex) { return new(check, State.Unknown, ex.Message, false, time.Elapsed.TotalSeconds); }
        // Случайный обрыв связи — ещё не поломка: один повтор.
        catch (Exception ex) when (attempt == 1 && Reason.IsNetwork(ex)) { await Task.Delay(1000); }
        catch (Exception ex) { return new(check, State.Broken, Reason.Of(ex), Reason.IsNetwork(ex), time.Elapsed.TotalSeconds); }
    }
}

enum State { Works, Broken, Unknown }
sealed record Result(Check Check, State State, string Text, bool Network, double Seconds);
