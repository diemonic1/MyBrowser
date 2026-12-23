using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MyBrowser.Next;

// Раздел «Синхронизация»: подключение к S3-хранилищу, проверка связи, размер до первой отправки, включение и состояние.
public sealed partial class SettingsPage
{
    private Action? _syncWatch;
    private bool _syncBusy;
    /// <summary>Итог последней проверки или подсчёта — остаётся на странице, пока её не перестроят заново с другим.</summary>
    private string? _syncResult;

    private void BuildSync()
    {
        if (_syncWatch == null)
        {
            // Состояние меняется само — открытая страница показывает это сразу. Пока синхронизация выключена, ничего не приходит,
            // поэтому поля ввода под руками не перестраиваются.
            _syncWatch = () => DispatcherQueue.TryEnqueue(() =>
            {
                if (Visibility == Visibility.Visible && !Searching && _pages[_page].Build == BuildSync) Rebuild();
            });
            SyncHub.Changed += _syncWatch;
            Unloaded += (_, _) => { if (_syncWatch != null) SyncHub.Changed -= _syncWatch; _syncWatch = null; };
        }
        var s = SyncHub.Settings;
        if (SyncHub.IsEnabled) BuildSyncOn(s);
        else BuildSyncOff(s);

        Group("Что синхронизируется");
        Note("Профили, приложения, закладки, история, настройки интерфейса и панелей, значки, список расширений. Открытые вкладки у каждого устройства свои: " +
             "вкладки других устройств открываются кнопкой с названием устройства слева от вкладок. История и вкладки отправляются через пять минут, " +
             "при закрытии браузера и когда вы открываете окно синхронизации, остальное — через несколько секунд. Данные расширения переносятся один раз — когда оно впервые ставится на новом устройстве.");
        Note("Расширения приезжают выключенными — включаете их вы сами, и на каждом устройстве отдельно.");
        Note("Не переносятся: входы на сайты (Windows шифрует их ключом компьютера — войти нужно один раз на каждом устройстве), места и размеры окон, " +
             "папка загрузок и список загрузок, монитор и аппаратное ускорение, автоимпорт закладок, уведомления.");
        Note("Профиль с паролем сверяется, только пока он открыт, и в облаке закрыт ещё и своим паролем.");
    }

    private void BuildSyncOn(SyncSettings s)
    {
        var state = SyncHub.Phase switch
        {
            SyncPhase.Error => "Ошибка: " + SyncHub.Error,
            SyncPhase.Synced => "Синхронизировано.",
            SyncPhase.Working => "Идёт синхронизация…",
            _ => "Есть неотправленные изменения.",
        };
        if (SyncHub.LastUtc is { } last) state += $" Последняя проверка: {last.ToLocalTime():HH:mm:ss}.";
        ButtonRow("Синхронизация включена", state, "Синхронизировать сейчас", SyncHub.SyncNow);
        foreach (var note in SyncHub.Notes) Note(note);

        Group("Устройства");
        Row(s.DeviceName, "Это устройство.", new Border());
        foreach (var d in SyncHub.Devices) Row(d.Name, $"Отправляло данные {d.Utc.ToLocalTime():dd.MM.yyyy HH:mm}.", new Border());

        BuildRequestStats(s);

        Group("Хранилище");
        Row(s.Bucket + "/" + s.Folder, s.Endpoint + ". Чтобы изменить подключение, отключите синхронизацию.", new Border());
        ButtonRow("Отключить", "Данные на этом устройстве останутся, но дальше будут меняться отдельно.", "Отключить…", DisableSync);
    }

    private bool _statsOpen;

    /// <summary>Свёрнутая «Статистика»: сколько запросов к хранилищу сделали за месяц все устройства.</summary>
    private void BuildRequestStats(SyncSettings s)
    {
        static string Number(long n) => n.ToString("#,0", System.Globalization.CultureInfo.GetCultureInfo("ru-RU"));
        FrameworkElement Total(long n) { var t = RowTitle(Number(n)); t.TextWrapping = TextWrapping.NoWrap; return t; }

        var devices = RequestStats.Current.Devices(s.DeviceName);
        var kinds = RequestStats.ByKind(devices);
        Group("Статистика");
        ButtonRow("Запросы к хранилищу", $"С 1 числа этого месяца, со всех устройств: {Number(kinds.Sum(k => k.Count))}.", _statsOpen ? "Скрыть" : "Показать",
            () => { _statsOpen = !_statsOpen; Rebuild(); });
        if (!_statsOpen) return;
        foreach (var (kind, count) in kinds)
            Row(kind, kind switch
            {
                "GET" => "Проверка, чтение и список файлов.",
                "PUT" => "Запись файлов.",
                "POST" => "Синхронизация таких запросов не делает.",
                "DELETE" => "Удаление старых файлов.",
                _ => "PATCH и остальные.",
            }, Total(count));
        foreach (var d in devices)
            Row(d.Name, string.Join(", ", RequestStats.ByKind([d]).Where(k => k.Count > 0).Select(k => k.Kind + " — " + Number(k.Count))) is { Length: > 0 } text ? text : "Запросов не было.",
                Total(d.Counts.Values.Sum()));
        Note("Числа других устройств — на момент, когда они последний раз отправляли данные. 1 числа каждого месяца счёт начинается заново.");
    }

    private void BuildSyncOff(SyncSettings s)
    {
        Group("Хранилище");
        SyncField("Адрес", "Сервер S3. У Cloud.ru — https://s3.cloud.ru.", s.Endpoint, v => s.Endpoint = v);
        SyncField("Регион", "У Cloud.ru — ru-central-1.", s.Region, v => s.Region = v);
        SyncField("Tenant ID", "Есть только у Cloud.ru. Для другого S3 оставьте пустым.", s.TenantId, v => s.TenantId = v);
        SyncField("Бакет", "Название бакета. Он должен быть приватным.", s.Bucket, v => s.Bucket = v);
        SyncField("Папка", "Папка внутри бакета — рядом могут лежать данные других программ.", s.Folder, v => s.Folder = v);
        SyncField("Key ID", "Ключ доступа. У других S3 называется Access Key.", s.KeyId, v => s.KeyId = v);
        SyncSecret("Key Secret", "Секретный ключ. Хранится на этом компьютере зашифрованным.", s.SecretProtected != null, v => s.Secret = v);

        Group("Это устройство");
        SyncField("Название", "Под этим именем его увидят другие устройства.", s.DeviceName, v => s.DeviceName = v);
        SyncSecret("Пароль синхронизации", "Придумайте сами, не короче 8 символов; на всех устройствах — один и тот же. Им шифруются данные до отправки: " +
            "хранилище видит только шифр. Забудете — копию в облаке не открыть (данные на устройствах останутся).",
            s.PasswordProtected != null, v => s.Password = v);

        Group("Проверка и включение");
        ButtonRow("Проверить связь", "Записывает в вашу папку маленький пробный файл, читает его и удаляет.", "Проверить",
            () => RunSync(async () => _syncResult = (await SyncHub.TestAsync()).Text), _syncBusy);
        ButtonRow("Посчитать размер", "Собирает и шифрует данные только в памяти — в облако ничего не уходит.", "Посчитать",
            () => RunSync(async () => _syncResult = (await SyncHub.MeasureAsync()).Text), _syncBusy);
        Row("Включить синхронизацию", "Сначала проверит связь и посчитает размер, потом спросит.",
            Button("Включить…", () => RunSync(EnableSyncAsync), primary: true, opacity: _syncBusy ? 0.4 : 1), "Включить");
        if (_syncBusy) Note("Подождите…");
        else if (_syncResult != null) Note(_syncResult);
    }

    private void SyncField(string title, string hint, string value, Action<string> set)
    {
        var box = Box(value, 320);
        box.TextChanged += (_, _) => set(box.Text.Trim());
        box.LostFocus += (_, _) => SaveSync();
        Row(title, hint, box);
    }

    private void SyncSecret(string title, string hint, bool saved, Action<string> set)
    {
        var box = DialogHost.PasswordBoxOf();
        box.Width = 320;
        box.PlaceholderText = saved ? "сохранён" : "";
        box.PasswordChanged += (_, _) => { if (box.Password.Length > 0) set(box.Password); };
        box.LostFocus += (_, _) => SaveSync();
        Row(title, hint, box);
    }

    private static void SaveSync()
    {
        try { SyncHub.Settings.Save(); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private async void RunSync(Func<Task> work)
    {
        if (_syncBusy) return;
        _syncBusy = true;
        _syncResult = null;
        SaveSync();
        Rebuild();
        try { await work(); }
        catch (Exception ex)
        {
            if (ex is not (S3Exception or SyncPasswordException or InvalidOperationException)) Journal.Log(ex);
            _syncResult = ex.Message;
        }
        _syncBusy = false;
        Rebuild();
    }

    private async Task EnableSyncAsync()
    {
        if (Host == null) return;
        var (text, hasOthers) = await SyncHub.TestAsync();
        // Первое устройство: сверить пароль не с чем, опечатка закрыла бы облачную копию навсегда.
        if (!hasOthers && await Host.Dialogs.AskPassword("Повторите пароль синхронизации", "Других устройств в облаке пока нет, проверить пароль не по чему.",
                pw => pw == SyncHub.Settings.Password ? null : "Не совпадает с введённым в настройках.") == null)
            return;
        var size = (await SyncHub.MeasureAsync()).Text;
        var answer = await Host.Dialogs.Choose("Включить синхронизацию?",
            text + "\n\nК отправке: " + size + "\n\n" + (hasOthers
                ? "Данные этого устройства объединятся с облачными: одинаковые закладки и приложения не удвоятся, а настройки возьмутся из облака."
                : "Это первое устройство: в облако уйдёт копия его данных."), "Включить", "Отмена");
        if (answer != 0) { _syncResult = size; return; }
        SyncHub.Enable();
    }

    private async void DisableSync()
    {
        if (Host == null) return;
        var answer = await Host.Dialogs.Choose("Отключить синхронизацию?",
            "Данные на этом устройстве останутся. Копию этого устройства в облаке можно оставить или удалить; копии других устройств не изменятся.",
            "Отключить", "Отключить и удалить копию");
        if (answer < 0) return;
        try { await SyncHub.DisableAsync(answer == 1); }
        catch (Exception ex)
        {
            Journal.Log(ex);
            await Host.Dialogs.Info("Синхронизация отключена", "Но копия в облаке не удалилась: " + ex.Message);
        }
        Rebuild();
    }
}
