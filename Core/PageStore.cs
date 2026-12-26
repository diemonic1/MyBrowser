using System.IO;

namespace MyBrowser;

/// <summary>Чья страница.</summary>
public enum PageOwnerKind
{
    /// <summary>Профиль, открытый в программе.</summary>
    OpenProfile,
    /// <summary>Другой профиль: со своими файлами, а у профиля с паролем — и со своим ключом.</summary>
    OtherProfile,
    /// <summary>Инкогнито: на диск ничего не пишется.</summary>
    Incognito,
}

/// <summary>
/// Куда страница пишет то, что о ней запоминают: посещения, заголовки, значки, звук сайтов. У каждой страницы владелец свой и до конца один:
/// ответы, которые пришли, когда в окне уже другой профиль, в чужие данные не попадают. Значения по умолчанию нет намеренно.
/// Пользоваться из потока интерфейса.
/// </summary>
public abstract class PageStore
{
    public abstract PageOwnerKind Kind { get; }

    /// <summary>Профиль закрыт (или инкогнито закончилось): история и закладки больше не принимают записей.</summary>
    public bool IsClosed { get; private set; }

    /// <summary>Файлы владельца для значков; null — писать некуда. Спрашивать перед самой записью, а не до ожидания.</summary>
    public abstract ProfileFiles? Files { get; }

    /// <summary>Закладки владельца; null — их нет или владелец закрыт.</summary>
    public abstract BookmarkStore? Bookmarks { get; }

    /// <summary>Можно ли помнить страницу: закрытые вкладки, вкладки на диске, вкладки для других устройств.</summary>
    public abstract bool KeepsPages { get; }

    /// <param name="siteId">Приложение, в котором открыли страницу; null — вкладка.</param>
    public abstract void RecordVisit(string url, string title, string? siteId);

    /// <summary>Заголовок страницы пришёл позже адреса.</summary>
    public abstract void UpdateTitle(string url, string title);

    /// <summary>Звук сайта (домен) выключен насовсем.</summary>
    public abstract bool IsMuted(string site);

    /// <returns>false — так и было.</returns>
    public abstract bool SetMuted(string site, bool muted);

    public virtual void Close() => IsClosed = true;
}

/// <summary>Страница профиля — открытого или другого.</summary>
public sealed class ProfilePageStore(PageOwnerKind kind, ProfileInfo profile, ProfileFiles files, BrowsingHistory history, BookmarkStore? bookmarks,
    Func<List<string>> mutedSites, Action settingsChanged) : PageStore
{
    private readonly bool _hadPassword = profile.HasPassword;

    public override PageOwnerKind Kind { get; } = kind != PageOwnerKind.Incognito ? kind : throw new ArgumentException("У инкогнито свой PageStore.", nameof(kind));

    private bool _forEdit;

    /// <summary>Профиль закрыли, чтобы задать или снять пароль: запоздавшие значки больше не нужны.</summary>
    public void CloseForEdit()
    {
        _forEdit = true;
        Close();
    }

    /// <summary>
    /// После закрытия значки ещё дописываются в свой профиль. Кроме случаев, когда профиль тем временем удалили, задали ему пароль или как раз
    /// задают: запоздавший файл лёг бы открытым рядом с зашифрованными данными, а смена пароля, увидев файл новее проверенных копий,
    /// не решилась бы удалить открытые (<see cref="PasswordChange"/>).
    /// </summary>
    public override ProfileFiles? Files =>
        IsClosed && (_forEdit || PasswordChange.IsUnfinished(profile.Id) || profile.HasPassword != _hadPassword || files is FolderFiles folder && !Directory.Exists(folder.Root)) ? null : files;

    // История и закладки открытого профиля — одни объекты на программу: после смены профиля в них уже данные следующего.
    public override BookmarkStore? Bookmarks => IsClosed ? null : bookmarks;
    public override bool KeepsPages => !IsClosed;

    public override void RecordVisit(string url, string title, string? siteId)
    {
        if (!IsClosed) history.Record(url, title, siteId);
    }

    public override void UpdateTitle(string url, string title)
    {
        if (!IsClosed) history.UpdateTitle(url, title);
    }

    /// <summary>
    /// Вкладка профиля с паролем в чужом окне: общий список сайтов без звука лежит в открытых настройках и уходит в облако, поэтому выбранное здесь
    /// живёт до закрытия профиля.
    /// </summary>
    private readonly Dictionary<string, bool>? _muted = kind == PageOwnerKind.OtherProfile && profile.HasPassword ? new() : null;

    public override bool IsMuted(string site) => _muted != null && _muted.TryGetValue(site, out var muted) ? muted : mutedSites().Contains(site);

    public override bool SetMuted(string site, bool muted)
    {
        if (_muted != null)
        {
            if (IsMuted(site) == muted) return false;
            _muted[site] = muted;
            return true;
        }
        var sites = mutedSites();
        if (sites.Contains(site) == muted) return false;
        if (muted) sites.Add(site); else sites.Remove(site);
        settingsChanged();
        return true;
    }
}

/// <summary>Страница инкогнито. Звук сайтов начинается с общего списка, а выбранное здесь живёт до закрытия и в настройки не попадает.</summary>
public sealed class IncognitoPageStore(Func<List<string>> mutedSites) : PageStore
{
    private readonly Dictionary<string, bool> _muted = new();

    public override PageOwnerKind Kind => PageOwnerKind.Incognito;
    public override ProfileFiles? Files => null;
    public override BookmarkStore? Bookmarks => null;
    public override bool KeepsPages => false;
    public override void RecordVisit(string url, string title, string? siteId) { }
    public override void UpdateTitle(string url, string title) { }
    public override bool IsMuted(string site) => _muted.TryGetValue(site, out var muted) ? muted : mutedSites().Contains(site);

    public override bool SetMuted(string site, bool muted)
    {
        if (IsMuted(site) == muted) return false;
        _muted[site] = muted;
        return true;
    }

    public override void Close()
    {
        base.Close();
        _muted.Clear();
    }
}
