using System.Security.Cryptography;

namespace MyBrowser.Next;

/// <summary>
/// Пароль профиля: задать, сменить, снять. Порядок такой, чтобы сбой на любом шаге не терял данные: зашифровать и проверить (открытые данные
/// на месте) → записать ключи в config.json с проверкой → только потом удалить открытые данные. Снятие — наоборот. Сами шаги и уборка после
/// обрыва — <see cref="PasswordChange"/>; выход из программы дожидается конца (<see cref="App.RunAloneAsync"/>).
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
        (string Title, string Text)? problem = null;
        if (!await App.RunAloneAsync(async () => problem = await EncryptCoreAsync(p, create))) return;
        BackgroundProfiles.Refresh(); // пароль не задался — фоновые уведомления профиля снова работают
        changed();
        if (problem is { } said && !App.IsExiting) await dialogs.Info(said.Title, said.Text);
    }

    /// <returns>Что не получилось; null — всё в порядке.</returns>
    private static async Task<(string Title, string Text)?> EncryptCoreAsync(ProfileInfo p, Func<(ProfileCrypto Crypto, byte[] PrivateKey)> create)
    {
        if (p.HasPassword || !Session.Config.Profiles.Contains(p)) return null; // пока вводили пароль
        byte[]? key = null;
        var current = p == Session.Profile;
        (string Title, string Text)? problem = null;
        try
        {
            await SyncHub.PauseAsync();
            if (current) await App.CloseProfileForEditAsync();
            // Профиль работал в фоне (уведомления) — его движок должен отпустить папку до шифрования.
            else
            {
                await BackgroundProfiles.StopAsync(p.Id);
                await OtherProfiles.CloseAsync(p, forEdit: true); // и его вкладки в окнах этого профиля — тоже
            }
            // Сеанс прошлого пароля, так и не записавшийся, не должен потом затереть новый data.vault.
            VaultFiles.DiscardPending(p.Id);
            (var crypto, key) = await Task.Run(create);
            var priv = key;
            // 1. Шифруем и проверяем. Открытые данные пока не трогаем.
            await Task.Run(() => PasswordChange.Seal(p, crypto, priv));
            // 2. Ключи — в config.json, сразу и с проверкой.
            var (oldNotify, oldLast) = (p.NotifyInBackground, Session.Config.LastPlainProfileId);
            Commit(() =>
            {
                p.Crypto = crypto;
                p.NotifyInBackground = false;
                if (oldLast == p.Id) Session.Config.LastPlainProfileId = DefaultProfile.Id;
            }, () =>
            {
                p.Crypto = null;
                p.NotifyInBackground = oldNotify;
                Session.Config.LastPlainProfileId = oldLast;
            });
            // Адреса его вкладок, сохранённых в окнах других профилей, открытыми тоже не остаются.
            SaveQueue.Flush();
            var others = Session.Config.Profiles.Where(o => o != p && !o.HasPassword && o != Session.Profile).Select(o => o.Id).ToList();
            await Task.Run(() => OtherProfileTabs.Forget(p.Id, others));
            // 3. Только теперь удаляем открытые данные. Не удалились — молчать нельзя: пользователь считает, что без пароля их не прочитать.
            if (!await Task.Run(() => PasswordChange.Finish(p)))
                problem = ("Открытые копии остались на диске", "Пароль профиля «" + p.Name + "» задан, данные зашифрованы, но прежние незашифрованные файлы удалились не все.\n\n" +
                    "Перезапустите программу — она попробует убрать их ещё раз. Почему не вышло, записано в errors.log.");
        }
        catch (Exception ex)
        {
            PrivateJournal.LogGeneral("Профиль не зашифровался", ex);
            problem = ("Не удалось зашифровать профиль", ex.Message + (p.HasPassword ? "" : "\n\nПрофиль остался без пароля, его данные не тронуты."));
            if (!p.HasPassword && ex is not UnsureException) await Task.Run(() => PasswordChange.Settle(p));
        }
        await ReopenAsync(p, current, key);
        return problem;
    }

    /// <summary>Настройки не записались, и какими они остались на диске — неизвестно: лишние копии уберёт следующий запуск, когда их прочитает.</summary>
    private sealed class UnsureException(Exception inner) : Exception(inner.Message, inner);

    /// <summary>Меняет настройки и сразу записывает их на диск; не записалось — возвращает как было.</summary>
    private static void Commit(Action change, Action undo)
    {
        change();
        try { Store.SaveChecked(Session.Config); }
        catch (Exception ex)
        {
            undo();
            // Ошибка могла прийти и после подмены файла: на диске должно быть то же, что в памяти.
            try { Store.SaveChecked(Session.Config); }
            catch { throw new UnsureException(ex); }
            throw;
        }
    }

    /// <summary>Профиль был открыт — открыть снова, таким, каким он стал; не открылся — основной. Программу закрывают — незачем. Ключ затирается.</summary>
    private static async Task ReopenAsync(ProfileInfo p, bool wasOpen, byte[]? key)
    {
        try
        {
            if (!wasOpen || App.IsExiting || Session.Profile != null) return;
            if (!await App.ReopenAsync(p, p.HasPassword ? key : null) && !App.IsExiting) await App.ReopenAsync(DefaultProfile, null);
            Session.SaveSoon();
        }
        finally { if (key != null) CryptographicOperations.ZeroMemory(key); }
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
        string? problem = null;
        if (!await App.RunAloneAsync(async () => problem = await RemoveCoreAsync(p, key)))
        {
            CryptographicOperations.ZeroMemory(key);
            return;
        }
        BackgroundProfiles.Refresh();
        changed();
        if (problem != null && !App.IsExiting) await dialogs.Info("Не удалось снять пароль", problem);
    }

    private static async Task<string?> RemoveCoreAsync(ProfileInfo p, byte[] key)
    {
        var current = p == Session.Profile;
        string? problem = null;
        try
        {
            if (p.Crypto is not { } crypto || !Session.Config.Profiles.Contains(p)) return null; // пока вводили пароль
            await SyncHub.PauseAsync();
            if (current) await App.CloseProfileForEditAsync();
            else await OtherProfiles.CloseAsync(p, forEdit: true); // открыт вкладками — закрываются, папка запечатывается
            // И папки прошлых запусков: без пароля их сочли бы ничьими и удалили.
            var (publicKey, stamp) = (Convert.FromBase64String(crypto.PublicKey), p.CreatedUtc);
            if (!await ProfileSealing.EnsureAsync(p)
                || !await Task.Run(() => ProfileRecovery.SealLeftovers(p.Id, publicKey, stamp, TimeSpan.FromSeconds(10))))
                throw new IOException("Данные последнего сеанса профиля не запечатались — снять пароль сейчас нельзя. " +
                                      "Перезапустите программу (она запечатает их сама) и попробуйте снова.");
            // 1. Расшифровываем в открытые папки и проверяем. Зашифрованное пока на месте.
            await Task.Run(() => PasswordChange.Unseal(p, key));
            // 2. config.json без ключей — сразу и с проверкой.
            Commit(() => p.Crypto = null, () => p.Crypto = crypto);
            // 3. Только теперь удаляем зашифрованное.
            await Task.Run(() => PasswordChange.Finish(p));
        }
        catch (Exception ex)
        {
            PrivateJournal.LogGeneral("Пароль профиля не снялся", ex);
            problem = ex.Message + (p.HasPassword ? "\n\nПрофиль остался с паролем, его зашифрованные данные не тронуты." : "");
            // Профиль с паролем не должен оставлять открытых копий.
            if (p.HasPassword && ex is not UnsureException) await Task.Run(() => PasswordChange.Settle(p));
        }
        finally { await ReopenAsync(p, current, key); }
        return problem;
    }
}
