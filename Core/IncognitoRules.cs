namespace MyBrowser;

/// <summary>
/// Кто держит сессию инкогнито (каждое её окно и каждая её вкладка в обычном окне) или другой профиль (его окна и вкладки). Ушёл последний —
/// сессии конец. Один и тот же второй раз не считается ни на входе, ни на выходе: лишний вызов не оставит сессию жить вечно и не закроет её под чужой вкладкой.
/// </summary>
public sealed class SessionUsers
{
    private readonly HashSet<object> _users = new(ReferenceEqualityComparer.Instance);

    public bool IsEmpty => _users.Count == 0;

    public void Enter(object user) => _users.Add(user);

    /// <returns>Ушёл последний.</returns>
    public bool Leave(object user) => _users.Remove(user) && _users.Count == 0;

    /// <summary>Уйдут все эти — сессия кончится.</summary>
    public bool EndsWithout(IEnumerable<object> leaving)
    {
        if (_users.Count == 0) return false;
        var gone = new HashSet<object>(leaving, ReferenceEqualityComparer.Instance);
        return _users.All(gone.Contains);
    }
}

/// <summary>Куда можно перенести вкладку.</summary>
public static class TabMoves
{
    /// <summary>
    /// Вкладке инкогнито место в любом окне, а в окне инкогнито — только ей: чужая вкладка писала бы оттуда в профиль, хотя окно обещает,
    /// что ничего не останется. В окне другого профиля — только вкладки этого же профиля: иначе не понять, чьё оно.
    /// </summary>
    /// <param name="tabProfile">Id профиля вкладки; null — инкогнито.</param>
    /// <param name="windowProfile">Id профиля, чьё окно; null — окно инкогнито.</param>
    public static bool CanJoin(PageOwnerKind tab, string? tabProfile, PageOwnerKind window, string? windowProfile) => window switch
    {
        PageOwnerKind.OpenProfile => true,
        PageOwnerKind.Incognito => tab == PageOwnerKind.Incognito,
        _ => tab == PageOwnerKind.OtherProfile && tabProfile != null && tabProfile == windowProfile,
    };
}

/// <summary>Пункты меню ссылки «Открыть в окне инкогнито», «Открыть во вкладке инкогнито».</summary>
public static class LinkMenu
{
    /// <summary>
    /// Сайты — всегда, файлы — только со страницы, которая сама открыта из файла: ссылку сайта на file:// движок открыть не даёт, и меню не
    /// должно его обходить (адрес вида file://сервер/… отдал бы чужому серверу данные для входа в Windows).
    /// </summary>
    public static bool CanOpen(string? link, string? page)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var to)) return false;
        if (to.Scheme == Uri.UriSchemeHttp || to.Scheme == Uri.UriSchemeHttps) return to.Host.Length > 0;
        return to.IsFile && Uri.TryCreate(page, UriKind.Absolute, out var from) && from.IsFile;
    }
}
