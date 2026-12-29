namespace MyBrowser;

/// <summary>Steps of opening a profile or incognito, in order.</summary>
public enum OpenStage { Data, Engine, Extensions, Page }

/// <summary>
/// Progress of opening a profile or incognito: a caption and a bar in place of the first page. The bar stands at the steps done and does not creep by itself;
/// inside a step it moves only when there is something to count, while unpacking the data of a password-protected profile (<see cref="UnpackProgress"/>).
/// It never goes back.
/// </summary>
/// <param name="incognito">Incognito is being opened, not a profile.</param>
/// <param name="extensions">The first page waits for extensions.</param>
/// <param name="unpack">Engine data is being unpacked; null: nothing to unpack.</param>
public sealed class OpenProgress(bool incognito = false, bool extensions = false, UnpackProgress? unpack = null)
{
    private readonly bool[] _done = [false, false, !extensions, false];
    private double _shown;

    /// <summary>Shares of the steps. Unpacking takes much longer than everything else.</summary>
    private double Weight(OpenStage stage) => (unpack != null, extensions, stage) switch
    {
        (true, _, OpenStage.Data) => 0.8,
        (true, _, OpenStage.Extensions) => 0,
        (true, _, _) => 0.1,
        (_, true, _) => 0.25,
        (_, _, OpenStage.Extensions) => 0,
        (_, _, OpenStage.Engine) => 0.4,
        _ => 0.3,
    };

    /// <summary>A step is done. The engine and extensions start side by side, each reports itself; the data is ready by then in any case.</summary>
    public void Done(OpenStage stage) => _done[(int)stage] = _done[(int)OpenStage.Data] = true;

    /// <summary>From 0 to 1.</summary>
    public double Value
    {
        get
        {
            var value = 0.0;
            foreach (var s in Enum.GetValues<OpenStage>())
                if (_done[(int)s]) value += Weight(s);
                else if (s == OpenStage.Data && unpack?.Value is { } part) value += Weight(s) * part;
            return _shown = Math.Max(_shown, Math.Min(1, value));
        }
    }

    /// <summary>What is being done now: the first step not done.</summary>
    public string Text
    {
        get
        {
            if (!_done[(int)OpenStage.Data]) return incognito ? L.T("open_progress.incognito") : unpack != null ? L.T("open_progress.unpacking") : L.T("open_progress.profile");
            if (!_done[(int)OpenStage.Engine]) return L.T("open_progress.engine");
            if (!_done[(int)OpenStage.Extensions]) return L.T("open_progress.extensions");
            return L.T("open_progress.page");
        }
    }
}
