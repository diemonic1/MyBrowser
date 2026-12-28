using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MyBrowser.Next;

/// <summary>
/// Расширения открытого профиля для интерфейса: список, вкл/выкл, закреплённые, удаление, установка и обновление.
/// Им пользуются кнопки у строки адреса, менеджер расширений и раздел настроек «Расширения».
/// Окна браузера подключают себя через делегаты (<see cref="OpenUrl"/>, <see cref="OpenOptions"/>…).
/// </summary>
public static class ExtensionsHub
{
    public const int MaxPinned = 10;

    public static ExtensionRuntime? Runtime { get; set; }
    /// <summary>Id открытого профиля MyBrowser.</summary>
    public static string ProfileId { get; set; } = "";
    /// <summary>Закреплённые расширения профиля (ссылка на список в данных профиля).</summary>
    public static List<string> Pinned { get; set; } = new();
    public static Action Save { get; set; } = () => { };
    public static Func<UiSettings> Ui { get; set; } = () => Session.Ui;
    /// <summary>Общие настройки поменялись здесь (размер попапа менеджера) — сохранить.</summary>
    public static Action SaveUi { get; set; } = () => { };
    public static Action<string> OpenUrl { get; set; } = _ => { };
    public static Action<string> OpenOptions { get; set; } = _ => { };
    /// <summary>Окно вопросов программы (DialogHost главного окна).</summary>
    public static Func<DialogHost?> Dialogs { get; set; } = () => null;
    /// <summary>Окно, над которым показываются системные окна выбора файла.</summary>
    public static Func<nint> Hwnd { get; set; } = () => 0;

    /// <summary>Список, состояние или закреплённые изменились: перерисовать.</summary>
    public static event Action? Changed;
    /// <summary>Значок, бейдж или подпись расширения изменились.</summary>
    public static event Action<string>? ActionChanged;

    private static int _changedPending;

    /// <summary>Сообщить, что список изменился. Несколько изменений подряд (установка, сверка, закрепление) —
    /// одна перерисовка: подписчики зовутся один раз, в потоке интерфейса, когда он освободится.</summary>
    public static void RaiseChanged()
    {
        if (Interlocked.Exchange(ref _changedPending, 1) == 1) return;
        UiThread.Post(() =>
        {
            _changedPending = 0;
            try { Changed?.Invoke(); } catch (Exception ex) { Journal.Log(ex); }
        });
    }

    public static void RaiseAction(string id)
    {
        try { ActionChanged?.Invoke(id); } catch (Exception ex) { Journal.Log(ex); }
    }

    static ExtensionsHub()
    {
        // Библиотека меняется и из фоновых задач (установка, импорт) — интерфейс обновляется в своём потоке.
        ExtensionLibrary.Changed += () => UiThread.Post(() => { _icons.Clear(); _actionIcons.Clear(); RaiseChanged(); });
    }

    // ───────────────────────────── список ─────────────────────────────

    /// <summary>Расширения этого профиля (удалённые отсюда не видны; сам менеджер в библиотеку не попадает).</summary>
    public static IReadOnlyList<ExtensionEntry> Visible =>
        ExtensionLibrary.Entries.Where(e => !IsHidden(e.Id) && e.Id != ExtensionLibrary.ManagerExtensionId).ToList();

    /// <summary>Работает сейчас.</summary>
    public static bool IsEnabled(string id) => Runtime?.IsEnabled(id) ?? (!Paused && IsOn(id));
    /// <summary>Включено пользователем, даже если сейчас отключены все (<see cref="Paused"/>).</summary>
    public static bool IsOn(string id) => Runtime?.IsOn(id) ?? (State(id) is { Enabled: true, Hidden: false });
    /// <summary>Удалено из этого профиля (файлы общие для всех профилей и остались).</summary>
    public static bool IsHidden(string id) => Runtime?.IsHidden(id) ?? (State(id)?.Hidden == true);
    /// <summary>Пока движок расширений запускается, их состояние — из данных открытого профиля: значки видны сразу, а не через секунды.</summary>
    private static ExtensionProfileState? State(string id) => Session.Profile != null ? Session.Data.Extensions.GetValueOrDefault(id) : null;
    /// <summary>Все расширения временно отключены.</summary>
    public static bool Paused => Runtime?.Paused ?? (Session.Profile != null && Session.Data.ExtensionsPaused);

    /// <summary>Работает со страницами этого владельца: у профиля — включено, у инкогнито — ещё и разрешено.</summary>
    internal static bool WorksIn(string id, TabContext context) => context.IsIncognito ? context.HasExtensions && WorksInIncognito(id) : context.Other == null && IsEnabled(id);

    private static bool WorksInIncognito(string id) => !Paused && IncognitoExtensions.IsAllowed(State(id), IncognitoSession.Forbids(id) != false);

    // ───────────────────────────── инкогнито ─────────────────────────────

    /// <summary>Галочка «Разрешить в режиме инкогнито» стоит.</summary>
    public static bool IsIncognitoAllowed(string id) => State(id)?.Incognito == true;

    /// <summary>Поставить или снять галочку. Снятая действует сразу; поставленная — см. <see cref="IncognitoNote"/>.</summary>
    public static async Task SetIncognitoAsync(string id, bool on)
    {
        if (Session.Profile == null || IsHidden(id)) return;
        if (!Session.Data.Extensions.TryGetValue(id, out var st)) Session.Data.Extensions[id] = st = new ExtensionProfileState();
        if (st.Incognito == on) return;
        st.Incognito = on;
        Save();
        RaiseChanged();
        await IncognitoSession.RefreshExtensionsAsync();
        RaiseChanged();
    }

    /// <summary>Что значит галочка: показывается рядом с ней.</summary>
    public const string IncognitoAbout = "Расширение будет видеть страницы, открытые в инкогнито. Пока инкогнито с расширениями открыто, его данные " +
        "лежат на диске во временной папке и стираются при закрытии — и данные сайтов, и всё, что записало само расширение. Настройки расширения каждый раз " +
        "берутся из профиля, изменённое в инкогнито не сохраняется. Чтобы инкогнито открывалось быстро, браузер хранит заготовку с установленными расширениями: " +
        "сайтов в ней не открывали.";

    /// <summary>Что с галочкой прямо сейчас; null — добавить нечего.</summary>
    public static string? IncognitoNote(string id)
    {
        if (IncognitoSession.Forbids(id) == true) return "Автор расширения запретил ему работать в инкогнито.";
        if (!IsIncognitoAllowed(id)) return null;
        if (!IsOn(id)) return "Сейчас расширение выключено — в инкогнито оно тоже не работает.";
        if (Paused) return "Сейчас отключены все расширения — в инкогнито тоже.";
        if (IncognitoSession.Current is not { } session) return null;
        return session.HasExtensions ? "Уже работает в открытом инкогнито: обновите открытые там страницы."
            : "Инкогнито сейчас открыто без расширений. Это заработает, когда вы закроете все окна и вкладки инкогнито и откроете его снова.";
    }

    /// <summary>Порядок как в D!EMONIC Extension Manager: включённые, затем dev, затем по алфавиту.</summary>
    public static IEnumerable<ExtensionEntry> Sorted(IEnumerable<ExtensionEntry> list) =>
        list.OrderByDescending(e => IsOn(e.Id)).ThenByDescending(e => e.IsDev)
            .ThenBy(e => DisplayName(e), StringComparer.CurrentCultureIgnoreCase);

    /// <summary>Разделы списка: сначала группы по ключевым словам (по порядку), затем все остальные.
    /// Название раздела — ключевые слова группы («Остальные» — для остальных; null — групп нет).</summary>
    public static List<(string? Title, List<ExtensionEntry> Items)> Sections(string? filter = null)
    {
        var list = Visible.Where(e => string.IsNullOrWhiteSpace(filter)
            || DisplayName(e).Contains(filter.Trim(), StringComparison.CurrentCultureIgnoreCase)).ToList();
        var result = new List<(string?, List<ExtensionEntry>)>();
        foreach (var g in Ui().ExtGroups ?? new())
        {
            var words = Keywords(g.Keywords);
            if (words.Count == 0) continue;
            var matched = list.Where(e => words.Any(w => DisplayName(e).Contains(w, StringComparison.CurrentCultureIgnoreCase))).ToList();
            if (matched.Count == 0) continue;
            result.Add((string.Join(", ", words), Sorted(matched).ToList()));
            list.RemoveAll(matched.Contains);
        }
        if (list.Count > 0) result.Add((result.Count > 0 ? "Остальные" : null, Sorted(list).ToList()));
        return result;
    }

    public static List<string> Keywords(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(w => w.Length > 0).ToList();

    public static string DisplayName(ExtensionEntry e)
    {
        var info = ExtensionLibrary.Info(e);
        return info.Name.Length > 0 ? info.Name : e.Name;
    }

    public static string TypeText(ExtensionEntry e) => e.Source switch
    {
        ExtensionSource.Store => "Chrome Web Store",
        ExtensionSource.Unpacked => "Распакованное (dev)",
        _ => "Перенесено из другого браузера",
    };

    // ───────────────────────────── значки ─────────────────────────────

    private static readonly Dictionary<string, ImageSource?> _icons = new();
    /// <summary>Значки, выставленные расширением (action.setIcon): одна запись на расширение и вкладку (или общий),
    /// с тем, из чего она сделана. Анимированный значок заменяет свою запись, а не копит новые.</summary>
    private static readonly Dictionary<string, (string Set, string? Base, ImageSource? Img)> _actionIcons = new();

    /// <summary>Значок расширения из манифеста.</summary>
    public static ImageSource? Icon(ExtensionEntry e, int size = 32)
    {
        var key = e.Id + "|" + e.Folder + "|" + size;
        if (_icons.TryGetValue(key, out var cached)) return cached;
        ImageSource? img = null;
        try
        {
            if (ExtensionLibrary.Info(e).IconPath(size) is { } rel)
                img = LoadImage(Path.Combine(ExtensionLibrary.PathOf(e), rel.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)));
        }
        catch (Exception ex) { Journal.Log(ex); }
        return _icons[key] = img;
    }

    /// <summary>Значок на кнопке: выставленный расширением (action.setIcon) или из манифеста.</summary>
    public static ImageSource? ActionIcon(ExtensionEntry e, ExtensionRuntime? rt, int? tabWindow)
    {
        var a = rt?.Action(e.Id);
        var set = a?.Get(tabWindow, p => p.Icon);
        if (set != null)
        {
            var iconBase = a!.Get(tabWindow, p => p.IconBase);
            var own = tabWindow is { } tw && a.PerTab.TryGetValue(tw, out var part) && part.Icon != null;
            var key = IconKey(rt!, own ? tabWindow : null, e.Id);
            ImageSource? img;
            if (_actionIcons.TryGetValue(key, out var c) && c.Set == set && c.Base == iconBase) img = c.Img;
            else
            {
                img = null;
                try
                {
                    if (set.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        var comma = set.IndexOf(',');
                        if (comma > 0) img = LoadImage(Convert.FromBase64String(set[(comma + 1)..]));
                    }
                    else if (ExtensionRuntime.ExtensionFile(e.Id, set, iconBase) is { } file)
                        img = LoadImage(file);
                }
                catch { /* значок не прочитался — из манифеста */ }
                // Запоминается и неудача: нечитаемый значок не декодируется заново при каждой перерисовке.
                _actionIcons[key] = (set, iconBase, img);
            }
            if (img != null) return img;
        }
        try
        {
            if (ExtensionLibrary.Info(e).IconPath(32, action: true) is { } rel)
            {
                var key = e.Id + "|" + e.Folder + "|action";
                if (_icons.TryGetValue(key, out var c)) return c;
                return _icons[key] = LoadImage(Path.Combine(ExtensionLibrary.PathOf(e), rel.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)));
            }
        }
        catch { /* ниже */ }
        return Icon(e);
    }

    private static ImageSource? LoadImage(string file) => File.Exists(file) ? LoadImage(File.ReadAllBytes(file)) : null;

    /// <summary>Картинка из байтов: читается сама, когда успеет (SVG и прочее, что WinUI не читает, остаётся пустым).</summary>
    private static ImageSource? LoadImage(byte[] bytes)
    {
        try
        {
            var bmp = new BitmapImage();
            var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            using (var writer = new Windows.Storage.Streams.DataWriter(stream))
            {
                writer.WriteBytes(bytes);
                _ = writer.StoreAsync().AsTask().Result;
                writer.DetachStream();
            }
            stream.Seek(0);
            _ = bmp.SetSourceAsync(stream);
            return bmp;
        }
        catch { return null; }
    }

    private static readonly Dictionary<string, ImageSource> _managerIcons = new();

    /// <summary>
    /// Значок кнопки менеджера: контур пазла, вариант v1–v11 или «custom» — своя картинка пользователя
    /// (<paramref name="custom"/>, data-адрес из настроек). Один готовый на вариант — перерисовка его не перечитывает.
    /// </summary>
    public static ImageSource ManagerIcon(string? variant, string? custom = null)
    {
        if (variant == "custom" && Images.FromDataUrl?.Invoke(custom) is ImageSource own) return own;
        var v = variant is { Length: > 0 } and not "custom" ? variant : "outline";
        if (_managerIcons.TryGetValue(v, out var cached)) return cached;
        var file = Path.Combine(AppContext.BaseDirectory, "Assets", "ext-icons", v + ".png");
        if (!File.Exists(file)) file = Path.Combine(AppContext.BaseDirectory, "Assets", "ext-icons", "outline.png");
        return _managerIcons[v] = new BitmapImage(new Uri(file));
    }

    /// <summary>Номера вкладок у движков профиля и инкогнито могут совпасть — значки у них раздельные.</summary>
    private static string IconKey(ExtensionRuntime rt, int? window, string id = "") => id + (rt.IsIncognito ? "|i" : "|") + window;

    /// <summary>Вкладку закрыли: её значки и настройки action больше не нужны.</summary>
    public static void TabClosed(ExtensionRuntime? rt, int window)
    {
        if (rt == null) return;
        rt.TabClosed(window);
        var suffix = IconKey(rt, window);
        foreach (var key in _actionIcons.Keys.Where(k => k.EndsWith(suffix, StringComparison.Ordinal)).ToList()) _actionIcons.Remove(key);
    }

    public static IReadOnlyList<string> ManagerIconVariants { get; } = new[] { "outline" }.Concat(Enumerable.Range(1, 11).Select(i => "v" + i)).ToList();

    // ───────────────────────────── действия ─────────────────────────────

    /// <summary>
    /// Приводит к библиотеке и состояниям профиля движок профиля и идущую сессию инкогнито. Дальше прежние папки расширений можно удалять:
    /// ими больше никто не пользуется.
    /// </summary>
    public static Task SyncAsync() => Task.WhenAll(Runtime?.SyncAsync() ?? Task.CompletedTask, IncognitoSession.RefreshExtensionsAsync());

    public static async Task SetEnabledAsync(string id, bool on)
    {
        if (Runtime == null) return;
        await Task.WhenAll(Runtime.SetEnabledAsync(id, on), IncognitoSession.RefreshExtensionsAsync());
        RaiseChanged();
    }

    /// <summary>Отключить все расширения или вернуть как было: включатся только те, что были включены.</summary>
    public static async Task SetPausedAsync(bool paused)
    {
        if (Runtime is not { } rt || rt.Paused == paused) return;
        rt.Paused = paused;
        Session.Data.ExtensionsPaused = paused;
        Save();
        RaiseChanged();
        await SyncAsync();
        RaiseChanged();
    }

    public static bool IsPinned(string id) => Pinned.Contains(id);

    /// <summary>Закрепить или открепить. false — закреплено уже 10 (сказать пользователю).</summary>
    public static bool TogglePin(string id)
    {
        if (Pinned.Remove(id)) { Save(); RaiseChanged(); return true; }
        if (Pinned.Count >= MaxPinned) return false;
        Pinned.Add(id);
        Save();
        RaiseChanged();
        return true;
    }

    public static async Task TogglePinWithMessageAsync(string id)
    {
        if (TogglePin(id)) return;
        if (Dialogs() is { } d) await d.Info("Закреплено уже " + MaxPinned + " расширений", "Чтобы закрепить это, сначала открепите одно из закреплённых.");
    }

    public static void MovePin(string id, int index)
    {
        var from = Pinned.IndexOf(id);
        if (from < 0) return;
        Pinned.RemoveAt(from);
        Pinned.Insert(Math.Clamp(index, 0, Pinned.Count), id);
        Save();
        RaiseChanged();
    }

    public static bool HasOptions(ExtensionEntry e) => ExtensionLibrary.Info(e).OptionsPage is { Length: > 0 };

    public static bool HasPopup(ExtensionEntry e) => Runtime?.PopupUrl(e.Id, null) != null;

    /// <summary>Удаление с вопросом: из этого профиля или из всех.</summary>
    public static async Task AskRemoveAsync(ExtensionEntry e)
    {
        if (Dialogs() is not { } d) return;
        var choice = await d.Choose("Удалить «" + DisplayName(e) + "»?",
            "Из этого профиля — расширение и его данные пропадут только здесь, в других профилях оно останется.\n" +
            "Везде — файлы расширения удаляются из программы и из всех профилей.",
            "Из этого профиля", "Везде");
        if (choice == 0) await RemoveAsync(e.Id, everywhere: false);
        else if (choice == 1) await RemoveAsync(e.Id, everywhere: true);
    }

    public static async Task RemoveAsync(string id, bool everywhere)
    {
        if (Pinned.Remove(id)) Save();
        if (everywhere)
        {
            await Task.Run(() => ExtensionLibrary.Remove(id)); // удаление папок — не в потоке интерфейса
            await SyncAsync();
        }
        else if (Runtime != null) await Task.WhenAll(Runtime.HideAsync(id), IncognitoSession.RefreshExtensionsAsync());
        RaiseChanged();
    }

    /// <summary>Поставили (или обновили) расширение — включить его в этом профиле.</summary>
    public static async Task InstalledAsync(ExtensionEntry e)
    {
        if (Runtime != null) await Task.WhenAll(Runtime.InstalledAsync(e.Id), IncognitoSession.RefreshExtensionsAsync());
        RaiseChanged();
    }

    /// <summary>Открыто окно выбора файла или папки: окно браузера неактивно, но менеджер расширений закрывать не нужно.</summary>
    public static bool Picking { get; private set; }

    /// <summary>«Загрузить распакованное»: папки с manifest.json (dev-расширения).</summary>
    public static async Task LoadUnpackedAsync()
    {
        var picker = new Windows.Storage.Pickers.FolderPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd());
        picker.FileTypeFilter.Add("*");
        Windows.Storage.StorageFolder? folder;
        Picking = true;
        try { folder = await picker.PickSingleFolderAsync(); }
        finally { Picking = false; }
        if (folder != null) await LoadUnpackedFoldersAsync([folder.Path]);
    }

    /// <summary>В папке (или в её подпапке) есть manifest.json — это распакованное расширение.</summary>
    public static bool LooksLikeExtension(string folder)
    {
        try
        {
            return Directory.Exists(folder) && (File.Exists(Path.Combine(folder, "manifest.json"))
                || Directory.EnumerateDirectories(folder).Any(d => File.Exists(Path.Combine(d, "manifest.json"))));
        }
        catch { return false; }
    }

    /// <summary>Ставит распакованные расширения из папок (выбранных в окне или перенесённых мышью).</summary>
    public static async Task LoadUnpackedFoldersAsync(IEnumerable<string> folders)
    {
        var errors = new List<string>();
        foreach (var folder in folders)
        {
            try
            {
                var dir = File.Exists(Path.Combine(folder, "manifest.json")) ? folder
                    : Directory.EnumerateDirectories(folder).FirstOrDefault(d => File.Exists(Path.Combine(d, "manifest.json")));
                if (dir == null) { errors.Add(Path.GetFileName(folder) + ": нет manifest.json"); continue; }
                // Копия папки и новый ключ — в фоне: окно не замирает на больших расширениях.
                var entry = await Task.Run(() => ExtensionLibrary.InstallFolder(dir, ExtensionSource.Unpacked, dir));
                await InstalledAsync(entry);
            }
            catch (Exception ex) { errors.Add(Path.GetFileName(folder) + ": " + ex.Message); }
        }
        WatchUnpacked();
        if (errors.Count > 0 && Dialogs() is { } d) await d.Info("Не всё загрузилось", string.Join("\n", errors));
    }

    public static async Task<ExtensionEntry?> InstallFromStoreAsync(string id)
    {
        try
        {
            var entry = await ExtensionLibrary.InstallFromStoreAsync(id);
            await InstalledAsync(entry);
            return entry;
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (Dialogs() is { } d) await d.Info("Расширение не установилось", ex.Message);
            return null;
        }
    }

    private static bool _updating;

    /// <summary>Проверка обновлений в Chrome Web Store; возвращает обновлённые.</summary>
    public static async Task<List<ExtensionEntry>> CheckUpdatesAsync()
    {
        if (_updating) return new();
        _updating = true;
        try
        {
            var updated = await ExtensionLibrary.UpdateFromStoreAsync();
            if (updated.Count == 0) return updated; // ничего не обновилось — перерисовывать и чистить нечего
            await SyncAsync();
            await Task.Run(() => ExtensionLibrary.CleanupFolders());
            RaiseChanged();
            return updated;
        }
        catch (Exception ex) { Journal.Log(ex); return new(); }
        finally { _updating = false; }
    }

    /// <summary>Скачать расширение файлом: CRX (для установки в Chrome) или ZIP.</summary>
    public static async Task DownloadPackageAsync(ExtensionEntry e, bool crx)
    {
        var name = string.Concat(DisplayName(e).Split(Path.GetInvalidFileNameChars())).Trim();
        var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = (name.Length > 0 ? name : e.Id) + " " + e.Version };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd());
        picker.FileTypeChoices.Add(crx ? "Расширение Chrome" : "Архив zip", [crx ? ".crx" : ".zip"]);
        Windows.Storage.StorageFile? file;
        Picking = true;
        try { file = await picker.PickSaveFileAsync(); }
        finally { Picking = false; }
        if (file == null) return;
        try { await File.WriteAllBytesAsync(file.Path, await ExtensionLibrary.PackageAsync(e, crx)); }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (Dialogs() is { } d) await d.Info("Не удалось сохранить", ex.Message);
        }
    }

    // ───────────────────────────── список в файле ─────────────────────────────

    /// <summary>Сохранить список расширений профиля в текстовый файл (<see cref="ExtensionListFile"/>).</summary>
    public static async Task ExportListAsync()
    {
        try
        {
            var items = Visible.OrderBy(DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(e => ExtensionListFile.From(e, DisplayName(e), IsOn(e.Id))).ToList();
            if (items.Count == 0)
            {
                if (Dialogs() is { } none) await none.Info("Сохранять нечего", "В этом профиле нет расширений.");
                return;
            }
            var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = $"extensions_{DateTime.Now:yyyy-MM-dd}" };
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd());
            picker.FileTypeChoices.Add("Текстовый файл", [".txt"]);
            Windows.Storage.StorageFile? file;
            Picking = true;
            try { file = await picker.PickSaveFileAsync(); }
            finally { Picking = false; }
            if (file == null) return;
            await File.WriteAllTextAsync(file.Path, ExtensionListFile.Write(items, DateTime.Now), new System.Text.UTF8Encoding(true));
            if (Dialogs() is { } d) await d.Info("Список сохранён", $"Расширений в списке: {items.Count}.");
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (Dialogs() is { } d) await d.Info("Список не сохранён", ex.Message);
        }
    }

    /// <summary>Поставить расширения из текстового файла. <paramref name="picked"/> — файл выбран, сейчас откроется окно установки.</summary>
    public static async Task ImportListAsync(Action? picked = null)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd());
            picker.FileTypeFilter.Add(".txt");
            picker.FileTypeFilter.Add("*");
            Windows.Storage.StorageFile? file;
            Picking = true;
            try { file = await picker.PickSingleFileAsync(); }
            finally { Picking = false; }
            if (file == null || Dialogs() is not { } d) return;
            picked?.Invoke();
            var content = await Task.Run(() => ExtensionListFile.ReadFile(file.Path));
            await d.InstallExtensionList(file.Name, content);
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (Dialogs() is { } d) await d.Info("Не удалось прочитать список", ex.Message);
        }
    }

    // ───────────────────────────── dev-расширения ─────────────────────────────

    private static readonly Dictionary<string, FileSystemWatcher> _watchers = new();
    /// <summary>Таймер «правки улеглись» у каждой папки: события файлов только переводят его, в интерфейс — одно обращение на пачку.</summary>
    private static readonly Dictionary<string, System.Threading.Timer> _devTimers = new();

    /// <summary>Следить за папками распакованных расширений: правка файла — копия обновляется, расширение перезагружается.</summary>
    public static void WatchUnpacked()
    {
        var dev = ExtensionLibrary.Entries.Where(e => e.IsDev && e.SourcePath is { Length: > 0 } && Directory.Exists(e.SourcePath)).ToList();
        foreach (var id in _watchers.Keys.Where(id => dev.All(e => e.Id != id)).ToList())
        {
            _watchers[id].Dispose();
            _watchers.Remove(id);
            if (_devTimers.Remove(id, out var t)) t.Dispose();
        }
        foreach (var e in dev)
        {
            if (_watchers.ContainsKey(e.Id)) continue;
            try
            {
                var w = new FileSystemWatcher(e.SourcePath!) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size };
                var id = e.Id;
                if (!_devTimers.TryGetValue(id, out var timer))
                    _devTimers[id] = timer = new System.Threading.Timer(_ => UiThread.Post(async () =>
                    {
                        try { await RefreshDevAsync(id); } catch (Exception ex) { Journal.Log(ex); }
                    }));
                // События приходят в фоновом потоке и пачками: каждое лишь откладывает таймер (900 мс тишины — обновить).
                FileSystemEventHandler h = (_, a) =>
                {
                    if (ExtensionPackage.InSkippedDir(a.FullPath)) return;
                    try { timer.Change(900, System.Threading.Timeout.Infinite); } catch (ObjectDisposedException) { /* папку уже не смотрим */ }
                };
                w.Changed += h; w.Created += h; w.Deleted += h;
                w.Renamed += (s, a) => h(s, a);
                w.EnableRaisingEvents = true;
                _watchers[e.Id] = w;
            }
            catch (Exception ex) { Journal.Log(ex); }
        }
    }

    /// <summary>Сверить dev-расширения с их папками (при запуске и по правке файла).</summary>
    public static async Task RefreshDevAsync(string? onlyId = null)
    {
        // Отпечатки папок и копирование — в фоне; сверка с движком — в потоке, откуда позвали (интерфейса).
        var changed = await Task.Run(() =>
        {
            var any = false;
            foreach (var e in ExtensionLibrary.Entries.Where(e => e.IsDev && (onlyId == null || e.Id == onlyId)).ToList())
            {
                try { any |= ExtensionLibrary.RefreshUnpacked(e); }
                catch (Exception ex) { Journal.Log(new Exception("Распакованное расширение «" + e.Name + "» не обновилось: " + ex.Message, ex)); }
            }
            return any;
        });
        if (!changed) return;
        await SyncAsync();
        await Task.Run(() => ExtensionLibrary.CleanupFolders());
        RaiseChanged();
    }
}
