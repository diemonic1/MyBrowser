using System.Diagnostics;
using System.Text;
using MyBrowser.Tests;

// Checks every external service the program depends on with real requests. Exit code: 0 — everything works, 1 — there are failures,
// 2 — no failures, but something could not be checked (a site asked for a captcha).
Console.OutputEncoding = Encoding.UTF8;
Console.WriteLine($"MyBrowser external services check (Windows), {DateTime.Now:dd.MM.yyyy HH:mm}");
Console.WriteLine();

var results = await Task.WhenAll(Checks.All.Select(RunAsync));
string? group = null;
foreach (var r in results)
{
    if (r.Check.Group != group) Console.WriteLine((group == null ? "" : Environment.NewLine) + (group = r.Check.Group));
    var (mark, color) = r.State switch
    {
        State.Works => ("[  OK  ]", ConsoleColor.Green),
        State.Broken => ("[ FAIL ]", ConsoleColor.Red),
        _ => ("[  ??  ]", ConsoleColor.Yellow),
    };
    Console.Write("  ");
    Paint(mark, color);
    Console.WriteLine($" {r.Check.Name}{(r.State == State.Works ? $" — {r.Text}" : "")} ({r.Seconds:0.0} s)");
    if (r.State == State.Works) continue;
    Console.WriteLine($"           Why:            {r.Text}");
    Console.WriteLine($"           What is lost:   {r.Check.Loss}");
    Console.WriteLine($"           Where in code:  {r.Check.Code}");
}

var broken = results.Where(r => r.State == State.Broken).ToList();
var unknown = results.Where(r => r.State == State.Unknown).ToList();
Console.WriteLine();
if (broken.Count == results.Length && broken.All(r => r.Network))
    Paint("RESULT: no service answered — there seems to be no internet, or a VPN/proxy is in the way.", ConsoleColor.Red);
else if (broken.Count > 0)
    Paint($"RESULT: {results.Length - broken.Count - unknown.Count} of {results.Length} work. Failed: {Names(broken)}.", ConsoleColor.Red);
else if (unknown.Count == 0)
    Paint($"RESULT: all {results.Length} checks passed.", ConsoleColor.Green);
if (unknown.Count > 0)
    Paint($"{(broken.Count > 0 ? Environment.NewLine : "RESULT: no failures. ")}Could not check: {Names(unknown)}.", ConsoleColor.Yellow);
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
        // A random connection drop is not a breakage yet: one retry.
        catch (Exception ex) when (attempt == 1 && Reason.IsNetwork(ex)) { await Task.Delay(1000); }
        catch (Exception ex) { return new(check, State.Broken, Reason.Of(ex), Reason.IsNetwork(ex), time.Elapsed.TotalSeconds); }
    }
}

enum State { Works, Broken, Unknown }
sealed record Result(Check Check, State State, string Text, bool Network, double Seconds);
