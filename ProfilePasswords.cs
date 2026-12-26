using System.Security.Cryptography;

namespace MyBrowser.Next;

/// <summary>
/// Пароль профиля: задать, сменить, снять (как в MainWindow.Profiles WPF-версии). Порядок такой, чтобы сбой на любом шаге
/// не терял данные: зашифровать и проверить (открытые данные на месте) → записать ключи в config.json с проверкой →
/// только потом удалить открытые данные. Снятие — наоборот.
/// </summary>
public sealed class ProfilePasswords(DialogHost dialogs, Action changed)
{
    private static ProfileInfo DefaultProfile => Session.Config.Profiles.First(p => p.IsDefault);

    public async void Set(ProfileInfo p)
    {
        if (p.IsDefault || App.IsSwitching) return;
        if (p.HasPassword) { Change(p); return; }
        // Этому профилю уже задали пароль на другом устройстве: нужен тот же пароль и те же ключи, иначе файлы не совпадут.
        if (SyncHub.SharedCrypto(p.Id) is { } shared)
        {
            byte[]? sharedKey = null;
            if (await dialogs.AskPassword("Пароль профиля «" + p.Name + "»",
                    "Этому профилю задали пароль на другом устройстве. Введите тот же пароль — данные профиля здесь зашифруются им.",
                    pw => (sharedKey = ProfileVault.Unlock(shared, pw)) == null ? "Неверный пароль." : null) != null)
                await EncryptAsync(p, () => (shared, sharedKey!));
            return;
        }
        var password = await dialogs.AskNewPassword("Пароль для профиля «" + p.Name + "»",
            "Все данные профиля — приложения, входы в аккаунты, закладки, история — будут храниться зашифрованными. " +
            "Без пароля их не открыть: если вы его забудете, данные профиля пропадут.");
        if (password == null) return;
        await EncryptAsync(p, () => ProfileVault.Create(password));
    }

    private async Task EncryptAsync(ProfileInfo p, Func<(ProfileCrypto Crypto, byte[] PrivateKey)> create)
    {
        if (App.IsSwitching) return;
        App.SetSwitching(true);
        byte[]? key = null;
        var current = p == Session.Profile;
        var committed = false;
        try
        {
            await SyncHub.PauseAsync();
            if (current) await App.CloseProfileForEditAsync();
            // Профиль работал в фоне (уведомления) — его движок должен отпустить папку до шифрования.
            else await BackgroundProfiles.StopAsync(p.Id, waitEngine: true);
            // Сеанс прошлого пароля, так и не записавшийся, не должен потом затереть новый data.vault.
            VaultFiles.DiscardPending(p.Id);
            var (crypto, priv) = await Task.Run(create);
            key = priv;
            var dir = ProfileStore.ProfileDir(p.Id);
            var web = ProfileStore.PlainWebDir(p);
            var dataVault = ProfileStore.DataVaultPath(p.Id);
            var webVault = ProfileStore.WebVaultPath(p.Id);
            var publicKey = Convert.FromBase64String(crypto.PublicKey);

            // 1. Шифруем и проверяем, что зашифрованное читается и совпадает. Открытые данные пока не трогаем.
            await Task.Run(() =>
            {
                var plain = new FolderFiles(dir);
                var files = new Dictionary<string, byte[]>();
                foreach (var f in plain.List(""))
                {
                    if (f is "avatar.png" or "data.vault" || f.EndsWith(".tmp") || f.EndsWith(".bak")) continue;
                    files[f] = File.ReadAllBytes(plain.PathOf(f)); // не прочиталось — исключение, а не тихий пропуск
                }
                ProfileVault.WriteFiles(dataVault, files, publicKey, p.CreatedUtc);
                var back = ProfileVault.ReadFiles(dataVault, priv);
                if (back.Count != files.Count || files.Any(kv => !back.TryGetValue(kv.Key, out var b) || !b.AsSpan().SequenceEqual(kv.Value)))
                    throw new InvalidDataException("Зашифрованная копия данных профиля не совпала с исходной.");
                if (Directory.Exists(web))
                {
                    ProfileVault.SealFolder(web, webVault, publicKey, p.CreatedUtc, deleteAfter: false);
                    ProfileVault.Verify(webVault, priv);
                }
            });

            // 2. Ключи — в config.json, сразу и с проверкой. Не записались — всё как было.
            var (oldNotify, oldLast) = (p.NotifyInBackground, Session.Config.LastPlainProfileId);
            p.Crypto = crypto;
            p.NotifyInBackground = false;
            if (Session.Config.LastPlainProfileId == p.Id) Session.Config.LastPlainProfileId = DefaultProfile.Id;
            try { Store.SaveChecked(Session.Config); }
            catch
            {
                p.Crypto = null;
                p.NotifyInBackground = oldNotify;
                Session.Config.LastPlainProfileId = oldLast;
                await Task.Run(() =>
                {
                    try { File.Delete(dataVault); } catch (Exception e) { Journal.Log(e); }
                    try { File.Delete(webVault); } catch (Exception e) { Journal.Log(e); }
                });
                throw;
            }
            committed = true;

            // 3. Только теперь удаляем открытые данные. Что-то не удалилось — данные целы (они в шифре), в журнал.
            await Task.Run(() =>
            {
                try
                {
                    foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                        if (Path.GetFileName(f) is not ("avatar.png" or "data.vault"))
                            try { File.Delete(f); } catch (Exception e) { Journal.Log(e); }
                    foreach (var d in Directory.GetDirectories(dir)) ProfileVault.DeleteFolder(d);
                    if (Directory.Exists(web)) ProfileVault.DeleteSealed(web);
                    ProfileVault.DeleteFolder(Path.Combine(ProfileStore.WebRoot, p.Id));
                }
                catch (Exception e) { Journal.Log(e); }
            });
            if (current)
            {
                App.SetSwitching(false);
                if (!await App.ReopenAsync(p, key)) await App.ReopenAsync(DefaultProfile, null);
                Session.SaveSoon();
            }
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            await dialogs.Info("Не удалось зашифровать профиль",
                ex.Message + (committed ? "" : "\n\nПрофиль остался без пароля, его данные не тронуты."));
            if (Session.Profile == null || Session.Files == null)
            {
                App.SetSwitching(false);
                // Пароль не задан — открываем тот же профиль, как был; иначе — основной.
                if (!(current && !committed && await App.ReopenAsync(p, null))) await App.ReopenAsync(DefaultProfile, null);
            }
        }
        finally
        {
            if (key != null) CryptographicOperations.ZeroMemory(key);
            App.SetSwitching(false);
            BackgroundProfiles.Refresh(); // пароль не задался — фоновые уведомления профиля снова работают
            changed();
        }
    }

    /// <summary>Сменить пароль: закрытый ключ шифруется новым паролем; не записалось в config.json — действует прежний.</summary>
    private async void Change(ProfileInfo p)
    {
        var key = await App.AskKeyAsync(p, "Сменить пароль профиля «" + p.Name + "»", "Сначала введите текущий пароль.");
        if (key == null) return;
        try
        {
            var password = await dialogs.AskNewPassword("Новый пароль профиля «" + p.Name + "»", "");
            if (password == null) return;
            var old = p.Crypto!;
            var updated = new ProfileCrypto { PublicKey = old.PublicKey };
            await Task.Run(() => ProfileVault.Rewrap(updated, key, password));
            p.Crypto = updated;
            try { Store.SaveChecked(Session.Config); }
            catch (Exception ex)
            {
                p.Crypto = old;
                await dialogs.Info("Пароль не сменился", "Не удалось записать настройки: " + ex.Message + "\n\nДействует прежний пароль.");
            }
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            await dialogs.Info("Пароль не сменился", ex.Message);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public async void Remove(ProfileInfo p)
    {
        if (!p.HasPassword || App.IsSwitching) return;
        var key = await App.AskKeyAsync(p, "Снять пароль с профиля «" + p.Name + "»",
            "Данные профиля будут храниться открыто, как у профиля без пароля. Введите текущий пароль.");
        if (key == null) return;
        if (App.IsSwitching) { CryptographicOperations.ZeroMemory(key); return; }
        App.SetSwitching(true);
        var current = p == Session.Profile;
        var committed = false;
        var unsealed = false;
        var written = new List<string>();
        var dir = ProfileStore.ProfileDir(p.Id);
        var web = ProfileStore.PlainWebDir(p);
        try
        {
            await SyncHub.PauseAsync();
            if (current) await App.CloseProfileForEditAsync();
            // И папки прошлых запусков: без пароля их сочли бы ничьими и удалили.
            var (publicKey, stamp) = (Convert.FromBase64String(p.Crypto!.PublicKey), p.CreatedUtc);
            if (!await ProfileSealing.EnsureAsync(p)
                || !await Task.Run(() => ProfileRecovery.SealLeftovers(p.Id, publicKey, stamp, TimeSpan.FromSeconds(10))))
                throw new IOException("Данные последнего сеанса профиля не запечатались — снять пароль сейчас нельзя. " +
                                      "Перезапустите программу (она запечатает их сама) и попробуйте снова.");
            var main = ProfileStore.WebVaultPath(p.Id);
            var recovery = ProfileStore.RecoveryVaultPath(p.Id);

            // 1. Расшифровываем в открытые папки и проверяем. Зашифрованное пока на месте.
            await Task.Run(() =>
            {
                var vault = VaultFiles.Open(p, key);
                var plain = new FolderFiles(dir);
                foreach (var (path, data) in vault.Snapshot())
                {
                    plain.WriteChecked(path, data, durable: true);
                    written.Add(path);
                    if (!File.ReadAllBytes(plain.PathOf(path)).AsSpan().SequenceEqual(data))
                        throw new InvalidDataException("Расшифрованный файл профиля не совпал: " + path);
                }
                // Остаток прошлой неудачной попытки — не смешиваем с данными из шифра.
                if (Directory.Exists(web)) ProfileVault.DeleteFolder(web);
                var source = File.Exists(recovery) ? recovery : main;
                if (File.Exists(source))
                {
                    unsealed = true;
                    ProfileVault.UnsealFolder(source, web, key);
                }
                // Папка движка без пароля — обычная: снимаем скрытость, которую ставит распаковка.
                try
                {
                    var info = new DirectoryInfo(web);
                    if (info.Exists) info.Attributes &= ~FileAttributes.Hidden;
                }
                catch { /* не важно */ }
                // Всё перенесено и проверено — сейф выбрасываем без записи (отложенная запись не воскресит data.vault).
                vault.Discard();
            });

            // 2. config.json без ключей — сразу и с проверкой. Не записалось — профиль остаётся с паролем.
            var crypto = p.Crypto;
            p.Crypto = null;
            try { Store.SaveChecked(Session.Config); }
            catch { p.Crypto = crypto; throw; }
            committed = true;

            // 3. Только теперь удаляем зашифрованное.
            await Task.Run(() =>
            {
                foreach (var f in new[] { ProfileStore.DataVaultPath(p.Id), main, recovery })
                    try { if (File.Exists(f)) File.Delete(f); } catch (Exception e) { Journal.Log(e); }
            });
            if (current)
            {
                App.SetSwitching(false);
                await App.ReopenAsync(p, null);
                Session.SaveSoon();
            }
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            await dialogs.Info("Не удалось снять пароль",
                ex.Message + (committed ? "" : "\n\nПрофиль остался с паролем, его зашифрованные данные не тронуты."));
            if (!committed)
            {
                // Убираем то, что успели расшифровать: профиль с паролем не должен оставлять открытых копий.
                await Task.Run(() =>
                {
                    var plain = new FolderFiles(dir);
                    foreach (var path in written)
                    {
                        plain.Delete(path);
                        try { File.Delete(plain.PathOf(path) + ".bak"); } catch { /* не важно */ }
                    }
                    if (unsealed) ProfileVault.DeleteFolder(web);
                });
            }
            if (Session.Profile == null || Session.Files == null) { App.SetSwitching(false); await App.ReopenAsync(DefaultProfile, null); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            App.SetSwitching(false);
            changed();
        }
    }
}
