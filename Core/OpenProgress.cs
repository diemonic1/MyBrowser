namespace MyBrowser;

/// <summary>Шаги открытия профиля или инкогнито, по порядку.</summary>
public enum OpenStage { Data, Engine, Extensions, Page }

/// <summary>
/// Ход открытия профиля или инкогнито — надпись и полоска на месте первой страницы. Полоска стоит на сделанных шагах и сама по себе не ползёт;
/// внутри шага она движется, только когда есть что считать, — при распаковке данных профиля с паролем (<see cref="UnpackProgress"/>).
/// Назад не идёт.
/// </summary>
/// <param name="incognito">Открывается инкогнито, а не профиль.</param>
/// <param name="extensions">Первая страница ждёт расширений.</param>
/// <param name="unpack">Данные движка распаковываются; null — распаковывать нечего.</param>
public sealed class OpenProgress(bool incognito = false, bool extensions = false, UnpackProgress? unpack = null)
{
    private readonly bool[] _done = [false, false, !extensions, false];
    private double _shown;

    /// <summary>Доли шагов. Распаковка намного дольше всего остального.</summary>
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

    /// <summary>Шаг сделан. Движок и расширения запускаются рядом, каждый отмечается сам; данные к этому времени готовы в любом случае.</summary>
    public void Done(OpenStage stage) => _done[(int)stage] = _done[(int)OpenStage.Data] = true;

    /// <summary>От 0 до 1.</summary>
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

    /// <summary>Что делается сейчас — первый несделанный шаг.</summary>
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
