namespace MyBrowser;

/// <summary>
/// Вкладка другого профиля в окне открытого: как она хранится между запусками и когда возвращается. Хранится только в
/// <see cref="WindowState.Tabs"/>. Адрес лежит не в <see cref="TabState.Url"/>, а в своём поле: прежние версии программы про
/// <see cref="TabState.ProfileId"/> не знают и открыли бы его в текущем профиле, а вкладку без адреса они пропускают.
/// </summary>
public static class OtherProfileTabs
{
    /// <summary>Можно ли открыть вкладку этого профиля. С паролем — пока он расшифрован: пароль ввели, и хоть одна его вкладка ещё открыта.</summary>
    public static bool CanOpen(ProfileInfo profile, ProfileInfo? opened, bool unlocked = false) => profile != opened && (!profile.HasPassword || unlocked);

    /// <summary>
    /// Можно ли запомнить такую вкладку за пределами её профиля: в настройках окна, среди закрытых. У профиля с паролем — нельзя: адрес и заголовок
    /// лежали бы открытыми в данных другого профиля. Поэтому после перезапуска его вкладки не возвращаются.
    /// </summary>
    public static bool CanRemember(ProfileInfo profile) => !profile.HasPassword;

    public static TabState Save(string profileId, string id, string url, string title, string? reaction) =>
        new() { Id = id, Url = "", Title = title, Reaction = reaction, ProfileId = profileId, OtherUrl = url };

    /// <summary>
    /// Профилю задали пароль: его вкладки убираются из данных закрытых профилей <paramref name="others"/> — и из резервной копии, поэтому
    /// запись дважды. Открытый профиль перезапишет свои сам.
    /// </summary>
    public static void Forget(string profileId, IEnumerable<string> others)
    {
        foreach (var id in others)
        {
            var dir = ProfileStore.ProfileDir(id);
            if (!File.Exists(Path.Combine(dir, ProfileStore.DataFile))) continue;
            var files = new FolderFiles(dir);
            var data = ProfileStore.LoadData(files);
            if (data.Windows.Sum(w => w.Tabs.RemoveAll(t => t.ProfileId == profileId)) == 0) continue;
            ProfileStore.SaveData(files, data);
            ProfileStore.SaveData(files, data);
        }
    }

    /// <summary>
    /// Чья сохранённая вкладка и её адрес; Owner == null — профиля окна. Профиль удалили или задали ему пароль — null: вкладка не возвращается,
    /// и уж тем более не открывается в другом профиле.
    /// </summary>
    public static (ProfileInfo? Owner, string Url)? Read(TabState state, IEnumerable<ProfileInfo> profiles, ProfileInfo? opened)
    {
        if (state.ProfileId is not { } id) return (null, state.Url);
        if (opened?.Id == id) return (null, state.OtherUrl ?? "");
        return profiles.FirstOrDefault(p => p.Id == id) is { } owner && CanOpen(owner, opened) ? (owner, state.OtherUrl ?? "") : null;
    }

    /// <summary>
    /// Об этом сайте уже уведомляет фоновое приложение того же профиля: вкладка промолчит, иначе об одном сообщении было бы два уведомления.
    /// </summary>
    public static bool NotifiesInBackground(IEnumerable<string> appUrls, string? origin) =>
        UrlUtil.HostOf(origin) is { Length: > 0 } host && appUrls.Any(u => UrlUtil.HostOf(u).Equals(host, StringComparison.OrdinalIgnoreCase));
}
