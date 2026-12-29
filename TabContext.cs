using Microsoft.UI.Xaml.Media.Imaging;

namespace MyBrowser.Next;

/// <summary>Чья вкладка — для показа: имя, цвет и значок. Профиля нет — инкогнито.</summary>
public sealed record TabOwner(ProfileInfo? Profile)
{
    public string Name => Profile?.Name ?? L.T("incognito.title");
    public string Color => Profile is { } p ? ProfileColor.Of(p) : TabContext.IncognitoColor;

    /// <summary>Круглый значок: аватарка профиля или маска.</summary>
    public Microsoft.UI.Xaml.FrameworkElement Badge(double size) => Profile is { } p ? ProfileBadge.Create(p, size) : IncognitoMask.Badge(size);
}

/// <summary>
/// Владелец страницы: каким движком её открывать и куда писать историю, значки, загрузки, звук сайтов. Есть у каждой страницы
/// (<see cref="PageView.Context"/>) и не меняется, пока она жива: вкладку переносят в другое окно — владелец едет с ней.
/// Ссылка, новое окно страницы, копия вкладки, поиск по картинке получают владельца той страницы, откуда их открыли; «+», строка адреса,
/// закладки, история — владельца окна (<see cref="MainWindow.WindowContext"/>). Везде это обязательный параметр: забытый владелец —
/// ошибка сборки, а не запись не туда.
/// </summary>
public sealed class TabContext(PageStore store, EngineHost engine, DownloadList downloads, ProfileInfo? profile)
{
    /// <summary>Цвет инкогнито: обводка или полоса вкладки. Цвета значка — в <see cref="IncognitoMask"/>.</summary>
    public const string IncognitoColor = "#554AD9";

    public PageStore Store { get; } = store;
    /// <summary>У другого профиля первое обращение запускает движок (<see cref="OtherProfile.Engine"/>).</summary>
    public EngineHost Engine => Other?.Engine ?? engine;
    /// <summary>Чужой профиль, чья это страница; null — страница открытого профиля или инкогнито.</summary>
    internal OtherProfile? Other { get; init; }
    /// <summary>Данные владельца прочитаны, страницу можно открывать. Ждать надо только у другого профиля.</summary>
    internal Task ReadyAsync() => Other?.ReadyAsync() ?? Task.CompletedTask;
    /// <summary>Профиль ещё ни разу не открывали: это не владелец, а его отсутствие.</summary>
    internal bool IsNone => Other == null && engine == EngineHost.None;
    public DownloadList Downloads { get; } = downloads;
    /// <summary>Профиль страницы; null — инкогнито.</summary>
    public ProfileInfo? Profile { get; } = profile;

    public PageOwnerKind Kind => Store.Kind;
    /// <summary>Страница инкогнито. Пока профиль ни разу не открыт, владельца нет совсем — это не она.</summary>
    public bool IsIncognito => Kind == PageOwnerKind.Incognito && !IsNone;
    /// <summary>Профиль закрыли: новые страницы не открываются, прежние не пишут.</summary>
    public bool IsClosed => Store.IsClosed;
    /// <summary>Страница профиля, открытого сейчас: только такие вкладки сохраняются, видны расширениям и пишут в историю уведомлений.</summary>
    public bool IsOpenProfile => Kind == PageOwnerKind.OpenProfile && !IsClosed;

    /// <summary>Расширения сессии инкогнито; null — у профиля или когда сессия идёт в приватном режиме, где они не работают.</summary>
    internal SessionExtensions? SessionExtensions { get; set; }
    /// <summary>Среда расширений, которой видны страницы этого владельца; null — такой нет или она ещё запускается.</summary>
    internal ExtensionRuntime? Extensions => IsOpenProfile ? ExtensionsHub.Runtime : SessionExtensions?.Runtime;
    /// <summary>У страниц этого владельца расширения работают, хотя бы и запускались ещё.</summary>
    internal bool HasExtensions => IsOpenProfile || SessionExtensions != null;

    public TabOwner Owner { get; } = new(profile);
    public string Name => Owner.Name;
    public string Color => Owner.Color;

    /// <summary>Сохранённый значок страницы: списки и кэш значков — открытого профиля, у остальных читается из своих файлов.</summary>
    public Task<BitmapImage?> IconForAsync(string url) => IsOpenProfile ? Icons.ForBookmarkAsync(url) : TabIcons.LoadAsync(Store.Files, url);

    // ───────────────────────────── открытый профиль ─────────────────────────────

    /// <summary>
    /// Владелец страниц открытого профиля. Профиля сейчас нет — последний закрытый (или <see cref="EngineHost.None"/>): страницу он не откроет
    /// и ничего не запишет.
    /// </summary>
    public static TabContext Open { get; private set; } = None();

    private static TabContext None()
    {
        var store = new IncognitoPageStore(() => []);
        store.Close();
        return new TabContext(store, EngineHost.None, new DownloadList(), null);
    }

    /// <summary>Профиль открыт (<see cref="Session.Open"/>), его движок запускается: дальше страницы — его.</summary>
    public static void OpenProfile(ProfileInfo profile, ProfileFiles files, EngineHost engine) =>
        MyBrowser.Next.Downloads.Open.Owner = Open = new TabContext(
            new ProfilePageStore(PageOwnerKind.OpenProfile, profile, files, Session.History, Session.Bookmarks, () => Session.Ui.MutedSites, Session.SaveSoon),
            engine, MyBrowser.Next.Downloads.Open, profile);

    /// <summary>Данные профиля сохранены и отпущены: его страницы, которые ещё не ответили, никуда не пишут.</summary>
    /// <param name="forEdit">Закрыт ради смены пароля: и запоздавшие значки в его папку не пишутся.</param>
    public static void CloseProfile(bool forEdit = false)
    {
        if (forEdit && Open.Store is ProfilePageStore store) store.CloseForEdit();
        else Open.Store.Close();
        ImageDrag.Forget(Open); // картинки со страниц профиля с паролем открытыми на диске не остаются
    }
}
