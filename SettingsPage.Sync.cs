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

        Group(L.T("settings.sync.what_group"));
        Note(L.T("settings.sync.what_note"));
        Note(L.T("settings.sync.extensions_note"));
        Note(L.T("settings.sync.not_synced_note"));
        Note(L.T("settings.sync.password_profile_note"));
    }

    private void BuildSyncOn(SyncSettings s)
    {
        var state = SyncHub.Phase switch
        {
            SyncPhase.Error => L.T("settings.sync.state_error", ("error", SyncHub.Error)),
            SyncPhase.Synced => L.T("settings.sync.state_synced"),
            SyncPhase.Working => L.T("settings.sync.state_working"),
            _ => L.T("settings.sync.state_waiting"),
        };
        if (SyncHub.LastUtc is { } last) state += " " + L.T("settings.sync.state_last_check", ("time", L.Date(last.ToLocalTime(), "HH:mm:ss")));
        ButtonRow(L.T("settings.sync.enabled"), state, L.T("settings.sync.sync_now_button"), SyncHub.SyncNow);
        foreach (var note in SyncHub.Notes) Note(note);

        Group(L.T("settings.sync.devices_group"));
        Row(s.DeviceName, L.T("settings.sync.this_device_hint"), new Border());
        foreach (var d in SyncHub.Devices) Row(d.Name, L.T("settings.sync.device_sent", ("date", L.Date(d.Utc.ToLocalTime(), "dd.MM.yyyy HH:mm"))), new Border());

        BuildRequestStats(s);

        Group(L.T("settings.sync.storage_group"));
        Row(s.Bucket + "/" + s.Folder, L.T("settings.sync.storage_hint", ("address", s.Endpoint)), new Border());
        ButtonRow(L.T("settings.sync.disable"), L.T("settings.sync.disable_hint"), L.T("settings.sync.disable_button"), DisableSync);
    }

    private bool _statsOpen;

    /// <summary>Свёрнутая «Статистика»: сколько запросов к хранилищу сделали за месяц все устройства.</summary>
    private void BuildRequestStats(SyncSettings s)
    {
        static string Number(long n) => n.ToString("#,0", L.Culture);
        static string KindName(string kind) => kind == RequestStats.Other ? L.T("settings.sync.requests_other_name") : kind;
        FrameworkElement Total(long n) { var t = RowTitle(Number(n)); t.TextWrapping = TextWrapping.NoWrap; return t; }

        var devices = RequestStats.Current.Devices(s.DeviceName);
        var kinds = RequestStats.ByKind(devices);
        Group(L.T("settings.sync.stats_group"));
        ButtonRow(L.T("settings.sync.requests"), L.T("settings.sync.requests_hint", ("count", L.Grouping(kinds.Sum(k => k.Count)))), _statsOpen ? L.T("common.hide") : L.T("common.show"),
            () => { _statsOpen = !_statsOpen; Rebuild(); });
        if (!_statsOpen) return;
        foreach (var (kind, count) in kinds)
            Row(KindName(kind), kind switch
            {
                "GET" => L.T("settings.sync.requests_get"),
                "PUT" => L.T("settings.sync.requests_put"),
                "POST" => L.T("settings.sync.requests_post"),
                "DELETE" => L.T("settings.sync.requests_delete"),
                _ => L.T("settings.sync.requests_other"),
            }, Total(count));
        foreach (var d in devices)
            Row(d.Name, string.Join(", ", RequestStats.ByKind([d]).Where(k => k.Count > 0).Select(k => KindName(k.Kind) + " — " + Number(k.Count))) is { Length: > 0 } text ? text : L.T("settings.sync.requests_none"),
                Total(d.Counts.Values.Sum()));
        Note(L.T("settings.sync.requests_note"));
    }

    private void BuildSyncOff(SyncSettings s)
    {
        Group(L.T("settings.sync.storage_group"));
        SyncField(L.T("settings.sync.endpoint"), L.T("settings.sync.endpoint_hint"), s.Endpoint, v => s.Endpoint = v);
        SyncField(L.T("settings.sync.region"), L.T("settings.sync.region_hint"), s.Region, v => s.Region = v);
        SyncField("Tenant ID", L.T("settings.sync.tenant_id_hint"), s.TenantId, v => s.TenantId = v);
        SyncField(L.T("settings.sync.bucket"), L.T("settings.sync.bucket_hint"), s.Bucket, v => s.Bucket = v);
        SyncField(L.T("settings.sync.folder"), L.T("settings.sync.folder_hint"), s.Folder, v => s.Folder = v);
        SyncField("Key ID", L.T("settings.sync.key_id_hint"), s.KeyId, v => s.KeyId = v);
        SyncSecret("Key Secret", L.T("settings.sync.key_secret_hint"), s.SecretProtected != null, v => s.Secret = v);

        Group(L.T("settings.sync.this_device_group"));
        SyncField(L.T("common.name"), L.T("settings.sync.device_name_hint"), s.DeviceName, v => s.DeviceName = v);
        SyncSecret(L.T("settings.sync.password"), L.T("settings.sync.password_hint"),
            s.PasswordProtected != null, v => s.Password = v);

        Group(L.T("settings.sync.enable_group"));
        ButtonRow(L.T("settings.sync.check"), L.T("settings.sync.check_hint"), L.T("settings.sync.check_button"),
            () => RunSync(async () => _syncResult = (await SyncHub.TestAsync()).Text), _syncBusy);
        ButtonRow(L.T("settings.sync.measure"), L.T("settings.sync.measure_hint"), L.T("settings.sync.measure_button"),
            () => RunSync(async () => _syncResult = (await SyncHub.MeasureAsync()).Text), _syncBusy);
        Row(L.T("settings.sync.enable"), L.T("settings.sync.enable_hint"),
            Button(L.T("settings.sync.enable_button"), () => RunSync(EnableSyncAsync), primary: true, opacity: _syncBusy ? 0.4 : 1), L.T("common.enable"));
        if (_syncBusy) Note(L.T("common.wait"));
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
        box.PlaceholderText = saved ? L.T("settings.sync.secret_saved") : "";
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
        if (!hasOthers && await Host.Dialogs.AskPassword(L.T("settings.sync.repeat_password_title"), L.T("settings.sync.repeat_password_text"),
                pw => pw == SyncHub.Settings.Password ? null : L.T("settings.sync.repeat_password_mismatch")) == null)
            return;
        var size = (await SyncHub.MeasureAsync()).Text;
        var answer = await Host.Dialogs.Choose(L.T("settings.sync.enable_title"),
            hasOthers ? L.T("settings.sync.enable_join_text", ("check", text), ("size", size))
                : L.T("settings.sync.enable_first_text", ("check", text), ("size", size)), L.T("common.enable"), L.T("common.cancel"));
        if (answer != 0) { _syncResult = size; return; }
        SyncHub.Enable();
    }

    private async void DisableSync()
    {
        if (Host == null) return;
        var answer = await Host.Dialogs.Choose(L.T("settings.sync.disable_title"),
            L.T("settings.sync.disable_text"),
            L.T("settings.sync.disable_confirm"), L.T("settings.sync.disable_and_delete"));
        if (answer < 0) return;
        try { await SyncHub.DisableAsync(answer == 1); }
        catch (Exception ex)
        {
            Journal.Log(ex);
            await Host.Dialogs.Info(L.T("settings.sync.disabled_title"), L.T("settings.sync.copy_not_deleted", ("error", ex.Message)));
        }
        Rebuild();
    }
}
