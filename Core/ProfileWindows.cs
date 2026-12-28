namespace MyBrowser;

/// <summary>
/// Окна другого профиля, когда сам профиль делают основным: они закрываются и открываются снова уже обычными его окнами. Между тем и другим
/// адреса и места — только здесь, в памяти: на диск они попадут уже с данными своего профиля. Получить их может только он сам.
/// </summary>
public sealed class WindowHandover
{
    private readonly Dictionary<string, List<WindowState>> _windows = new();

    /// <summary>Окно, где открыта только стартовая, не запоминается: возвращать в нём нечего.</summary>
    public void Keep(string profileId, IEnumerable<WindowState> windows)
    {
        var kept = windows.Where(w => w.Tabs.Count > 0).ToList();
        if (kept.Count == 0) return;
        if (_windows.TryGetValue(profileId, out var already)) already.AddRange(kept);
        else _windows[profileId] = kept;
    }

    /// <summary>Окна этого профиля; второй раз — уже ничего.</summary>
    public List<WindowState> Take(string? profileId) => profileId != null && _windows.Remove(profileId, out var windows) ? windows : [];

    /// <summary>
    /// Профиль, ради которого их закрыли, не открылся: чьи остались и какие в них были адреса. Дальше их здесь нет. Профиля с паролем в ответе не бывает:
    /// его адреса нельзя отдавать другому профилю.
    /// </summary>
    public List<(ProfileInfo Profile, string Url)> Drop(IEnumerable<ProfileInfo> profiles)
    {
        var left = profiles.Where(p => _windows.ContainsKey(p.Id) && OtherProfileTabs.CanRemember(p))
            .SelectMany(p => _windows[p.Id].SelectMany(w => w.Tabs).Select(t => (p, t.Url))).ToList();
        _windows.Clear();
        return left;
    }
}
