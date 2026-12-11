using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MyBrowser;

/// <summary>
/// Расширения открытого профиля для интерфейса: список, вкл/выкл, закреплённые, удаление, установка и обновление.
/// Им пользуются кнопки у строки адреса, менеджер расширений и раздел настроек «Расширения».
/// Окна браузера подключают себя через делегаты (<see cref="OpenUrl"/>, <see cref="OpenExtensionPopup"/>…).
/// </summary>
public static class ExtensionsHub
{
    public const int MaxPinned = 10;

    public static ExtensionRuntime? Runtime { get; set; }
    /// <summary>Закреплённые расширения профиля (ссылка на список в данных профиля).</summary>
    public static List<string> Pinned { get; set; } = new();
    public static Action Save { get; set; } = () => { };
    public static Func<UiSettings> Ui { get; set; } = () => new UiSettings();
    /// <summary>Общие настройки поменялись здесь (размер попапа менеджера) — сохранить.</summary>
    public static Action SaveUi { get; set; } = () => { };
    public static Action<string> OpenUrl { get; set; } = _ => { };
    /// <summary>Открыть попап расширения (из менеджера: у кнопки менеджера того окна, откуда он открыт).</summary>
    public static Action<string, Window?> OpenExtensionPopup { get; set; } = (_, _) => { };
    public static Action<string> OpenOptions { get; set; } = _ => { };
    public static Func<Window?> ActiveWindow { get; set; } = () => Application.Current?.MainWindow;

    /// <summary>Список, состояние или закреплённые изменились: перерисовать.</summary>
    public static event Action? Changed;
    /// <summary>Значок, бейдж или подпись расширения изменились.</summary>
    public static event Action<string>? ActionChanged;

    public static void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch (Exception ex) { App.Log(ex); }
    }

    public static void RaiseAction(string id)
    {
        try { ActionChanged?.Invoke(id); } catch (Exception ex) { App.Log(ex); }
    }

    static ExtensionsHub()
    {
        // Библиотека меняется и из фоновых задач (установка, импорт) — интерфейс обновляется в своём потоке.
        ExtensionLibrary.Changed += () => Application.Current?.Dispatcher.BeginInvoke(() => { _icons.Clear(); RaiseChanged(); });
    }

    // ───────────────────────────── список ─────────────────────────────

    /// <summary>Расширения этого профиля (удалённые отсюда не видны; сам менеджер в библиотеку не попадает).</summary>
    public static IReadOnlyList<ExtensionEntry> Visible =>
        ExtensionLibrary.Entries.Where(e => Runtime?.IsHidden(e.Id) != true && e.Id != ExtensionLibrary.ManagerExtensionId).ToList();

    public static bool IsEnabled(string id) => Runtime?.IsEnabled(id) == true;

    /// <summary>Порядок как в D!EMONIC Extension Manager: включённые, затем dev, затем по алфавиту.</summary>
    public static IEnumerable<ExtensionEntry> Sorted(IEnumerable<ExtensionEntry> list) =>
        list.OrderByDescending(e => IsEnabled(e.Id)).ThenByDescending(e => e.IsDev)
            .ThenBy(e => DisplayName(e), StringComparer.CurrentCultureIgnoreCase);

    /// <summary>Разделы списка: сначала группы по ключевым словам (по порядку), затем все остальные.</summary>
    public static List<List<ExtensionEntry>> Sections(string? filter = null)
    {
        var list = Visible.Where(e => string.IsNullOrWhiteSpace(filter)
            || DisplayName(e).Contains(filter.Trim(), StringComparison.CurrentCultureIgnoreCase)).ToList();
        var result = new List<List<ExtensionEntry>>();
        foreach (var g in Ui().ExtGroups ?? new())
        {
            var words = Keywords(g.Keywords);
            if (words.Count == 0) continue;
            var matched = list.Where(e => words.Any(w => DisplayName(e).Contains(w, StringComparison.CurrentCultureIgnoreCase))).ToList();
            if (matched.Count == 0) continue;
            result.Add(Sorted(matched).ToList());
            list.RemoveAll(matched.Contains);
        }
        if (list.Count > 0) result.Add(Sorted(list).ToList());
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
        catch (Exception ex) { App.Log(ex); }
        return _icons[key] = img;
    }

    /// <summary>Значок на кнопке: выставленный расширением (action.setIcon) или из манифеста.</summary>
    public static ImageSource? ActionIcon(ExtensionEntry e, int? tabWindow)
    {
        var a = Runtime?.Action(e.Id);
        var set = a?.Get(tabWindow, p => p.Icon);
        if (set != null)
        {
            var key = "a|" + e.Id + "|" + set.GetHashCode() + "|" + (a!.Get(tabWindow, p => p.IconBase) ?? "");
            if (_icons.TryGetValue(key, out var cached) && cached != null) return cached;
            ImageSource? img = null;
            try
            {
                if (set.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    var comma = set.IndexOf(',');
                    if (comma > 0) img = LoadImage(Convert.FromBase64String(set[(comma + 1)..]));
                }
                else if (ExtensionRuntime.ExtensionFile(e.Id, set, a.Get(tabWindow, p => p.IconBase)) is { } file)
                    img = LoadImage(file);
            }
            catch { /* значок не прочитался — из манифеста */ }
            if (img != null) return _icons[key] = img;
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

    private static ImageSource? LoadImage(byte[] bytes)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(bytes);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; /* svg и прочее, что WPF не читает */ }
    }

    private static ImageSource? _outline;

    /// <summary>Контур пазла, как у кнопки расширений в Chrome (значок шрифта Segoe, белый).</summary>
    private static ImageSource Outline()
    {
        if (_outline != null) return _outline;
        var text = new FormattedText("\uEA86", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            32, Brushes.White, 1.0);
        var brush = new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xE8));
        var image = new DrawingImage(new GeometryDrawing(brush, null, text.BuildGeometry(new Point(0, 0))));
        image.Freeze();
        return _outline = image;
    }

    /// <summary>Значок кнопки менеджера: контур пазла или вариант v1–v11.</summary>
    public static ImageSource ManagerIcon(string? variant)
    {
        if (variant is null or "" or "outline") return Outline();
        var v = variant;
        try { return new BitmapImage(new Uri($"pack://application:,,,/Assets/ext-icons/{v}.png")); }
        catch { return new BitmapImage(new Uri("pack://application:,,,/Assets/ext-icons/v11.png")); }
    }

    public static IReadOnlyList<string> ManagerIconVariants { get; } = new[] { "outline" }.Concat(Enumerable.Range(1, 11).Select(i => "v" + i)).ToList();

    // ───────────────────────────── действия ─────────────────────────────

    public static async Task SetEnabledAsync(string id, bool on)
    {
        if (Runtime == null) return;
        await Runtime.SetEnabledAsync(id, on);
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

    public static void TogglePinWithMessage(string id, Window? owner)
    {
        if (TogglePin(id)) return;
        Dialogs.Info(owner, "Закреплено уже " + MaxPinned + " расширений", "Чтобы закрепить это, сначала открепите одно из закреплённых.");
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
    public static async Task AskRemoveAsync(ExtensionEntry e, Window? owner)
    {
        var choice = Dialogs.Choose(owner, "Удалить «" + DisplayName(e) + "»?",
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
            ExtensionLibrary.Remove(id);
            if (Runtime != null) await Runtime.SyncAsync();
        }
        else if (Runtime != null) await Runtime.HideAsync(id);
        RaiseChanged();
    }

    /// <summary>Поставили (или обновили) расширение — включить его в этом профиле.</summary>
    public static async Task InstalledAsync(ExtensionEntry e)
    {
        if (Runtime != null) await Runtime.InstalledAsync(e.Id);
        RaiseChanged();
    }

    /// <summary>«Загрузить распакованное»: папки с manifest.json (dev-расширения).</summary>
    public static async Task LoadUnpackedAsync(Window? owner)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Папка распакованного расширения (с manifest.json)", Multiselect = true };
        if (dialog.ShowDialog(owner) != true) return;
        await LoadUnpackedFoldersAsync(dialog.FolderNames, owner);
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
    public static async Task LoadUnpackedFoldersAsync(IEnumerable<string> folders, Window? owner)
    {
        var errors = new List<string>();
        foreach (var folder in folders)
        {
            try
            {
                var dir = File.Exists(Path.Combine(folder, "manifest.json")) ? folder
                    : Directory.EnumerateDirectories(folder).FirstOrDefault(d => File.Exists(Path.Combine(d, "manifest.json")));
                if (dir == null) { errors.Add(Path.GetFileName(folder) + ": нет manifest.json"); continue; }
                var entry = ExtensionLibrary.InstallFolder(dir, ExtensionSource.Unpacked, dir);
                await InstalledAsync(entry);
            }
            catch (Exception ex) { errors.Add(Path.GetFileName(folder) + ": " + ex.Message); }
        }
        WatchUnpacked();
        if (errors.Count > 0) Dialogs.Info(owner, "Не всё загрузилось", string.Join("\n", errors));
    }

    public static async Task<ExtensionEntry?> InstallFromStoreAsync(string id, Window? owner)
    {
        try
        {
            var entry = await ExtensionLibrary.InstallFromStoreAsync(id);
            await InstalledAsync(entry);
            return entry;
        }
        catch (Exception ex)
        {
            App.Log(ex);
            Dialogs.Info(owner, "Расширение не установилось", ex.Message);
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
            if (updated.Count > 0 && Runtime != null) await Runtime.SyncAsync();
            ExtensionLibrary.CleanupFolders();
            RaiseChanged();
            return updated;
        }
        catch (Exception ex) { App.Log(ex); return new(); }
        finally { _updating = false; }
    }

    /// <summary>Скачать расширение файлом: CRX (для установки в Chrome) или ZIP.</summary>
    public static async Task DownloadPackageAsync(ExtensionEntry e, bool crx, Window? owner)
    {
        var name = string.Concat(DisplayName(e).Split(Path.GetInvalidFileNameChars())).Trim();
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Сохранить расширение",
            FileName = (name.Length > 0 ? name : e.Id) + " " + e.Version + (crx ? ".crx" : ".zip"),
            Filter = crx ? "Расширение Chrome|*.crx" : "Архив zip|*.zip",
        };
        if (dialog.ShowDialog(owner) != true) return;
        try { await File.WriteAllBytesAsync(dialog.FileName, await ExtensionLibrary.PackageAsync(e, crx)); }
        catch (Exception ex) { App.Log(ex); Dialogs.Info(owner, "Не удалось сохранить", ex.Message); }
    }

    // ───────────────────────────── dev-расширения ─────────────────────────────

    private static readonly Dictionary<string, FileSystemWatcher> _watchers = new();
    private static readonly Dictionary<string, System.Windows.Threading.DispatcherTimer> _devTimers = new();

    /// <summary>Следить за папками распакованных расширений: правка файла — копия обновляется, расширение перезагружается.</summary>
    public static void WatchUnpacked()
    {
        var dev = ExtensionLibrary.Entries.Where(e => e.IsDev && e.SourcePath is { Length: > 0 } && Directory.Exists(e.SourcePath)).ToList();
        foreach (var id in _watchers.Keys.Where(id => dev.All(e => e.Id != id)).ToList())
        {
            _watchers[id].Dispose();
            _watchers.Remove(id);
        }
        foreach (var e in dev)
        {
            if (_watchers.ContainsKey(e.Id)) continue;
            try
            {
                var w = new FileSystemWatcher(e.SourcePath!) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size };
                var id = e.Id;
                FileSystemEventHandler h = (_, a) =>
                {
                    if (a.FullPath.Contains(Path.DirectorySeparatorChar + ".git")) return;
                    Application.Current?.Dispatcher.BeginInvoke(() => DevChanged(id));
                };
                w.Changed += h; w.Created += h; w.Deleted += h;
                w.Renamed += (s, a) => h(s, a);
                w.EnableRaisingEvents = true;
                _watchers[e.Id] = w;
            }
            catch (Exception ex) { App.Log(ex); }
        }
    }

    private static void DevChanged(string id)
    {
        if (!_devTimers.TryGetValue(id, out var t))
        {
            t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            t.Tick += async (_, _) =>
            {
                t.Stop();
                await RefreshDevAsync(id);
            };
            _devTimers[id] = t;
        }
        t.Stop();
        t.Start();
    }

    /// <summary>Сверить dev-расширения с их папками (при запуске и по правке файла).</summary>
    public static async Task RefreshDevAsync(string? onlyId = null)
    {
        var changed = false;
        foreach (var e in ExtensionLibrary.Entries.Where(e => e.IsDev && (onlyId == null || e.Id == onlyId)).ToList())
        {
            try { changed |= ExtensionLibrary.RefreshUnpacked(e); }
            catch (Exception ex) { App.Log(new Exception("Распакованное расширение «" + e.Name + "» не обновилось: " + ex.Message, ex)); }
        }
        if (changed && Runtime != null) await Runtime.SyncAsync();
        if (changed) { ExtensionLibrary.CleanupFolders(); RaiseChanged(); }
    }
}
