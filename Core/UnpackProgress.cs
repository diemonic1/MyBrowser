namespace MyBrowser;

/// <summary>
/// Сколько данных движка профиля с паролем уже распаковано: полоска на месте страницы. Распаковка только складывает числа, а считает и рисует
/// тот, кто спрашивает, — её саму это не замедляет.
/// Сколько всего байт внутри архива, до конца чтения неизвестно. Поэтому доля — это «сколько прочитано от архива» × «сколько из прочитанного
/// уже записано»: чтение обгоняет запись на десятки мегабайт, и одно без другого врало бы.
/// </summary>
public sealed class UnpackProgress
{
    /// <summary>Создать файл в папке EFS долго при любом размере (docs/ARCHITECTURE.md, п. 60): мелкий файл весит не только своими байтами.</summary>
    private const long FileCost = 256 * 1024;

    private readonly object _lock = new();
    private long _taken, _written, _end;
    private double _read, _shown;

    /// <summary>От 0 до 1, назад не идёт; null — распаковка ещё не началась (ждёт, пока запечатается прошлый сеанс).</summary>
    public double? Value
    {
        get
        {
            lock (_lock)
            {
                if (_end == 0) return null;
                if (_taken > 0) _shown = Math.Max(_shown, Math.Min(1, _read * _written / _taken));
                return _shown;
            }
        }
    }

    /// <param name="end">Где в файле архива кончаются данные: дальше — случайный хвост, его не читают.</param>
    internal void Start(long end)
    {
        lock (_lock) _end = Math.Max(1, end);
    }

    /// <summary>Архив прочитан до этого места.</summary>
    internal void ReadTo(long position)
    {
        lock (_lock) _read = Math.Max(_read, Math.Min(1, (double)position / _end));
    }

    /// <summary>Файл пошёл в работу.</summary>
    internal void Take(long length)
    {
        lock (_lock) _taken += length + FileCost;
    }

    internal void Wrote(long bytes)
    {
        lock (_lock) _written += bytes;
    }

    /// <summary>Файл закрыт и лежит на диске.</summary>
    internal void FileDone() => Wrote(FileCost);

    /// <summary>Всё записано.</summary>
    internal void Finish()
    {
        lock (_lock) (_end, _shown) = (Math.Max(1, _end), 1);
    }
}
