using System.Security.Cryptography;

namespace MyBrowser.Next;

/// <summary>
/// Profile password: set, change, remove. The order is such that a failure at any step loses no data: encrypt and verify (open data
/// still in place) → write keys to config.json with verification → only then delete the open data. Removal is the reverse. The steps and cleanup after
/// an interruption are in <see cref="PasswordChange"/>; program exit waits for the end (<see cref="App.RunAloneAsync"/>).
/// </summary>
public sealed class ProfilePasswords(DialogHost dialogs, Action changed)
{
    private static ProfileInfo DefaultProfile => Session.Config.Profiles.First(p => p.IsDefault);

    public async void Set(ProfileInfo p)
    {
        if (p.IsDefault || App.IsSwitching) return;
        if (p.HasPassword) { Change(p); return; }
        // This profile already got a password on another device: the same password and keys are needed, otherwise the files will not match.
        if (SyncHub.SharedCrypto(p.Id) is { } shared)
        {
            byte[]? sharedKey = null;
            if (await dialogs.AskPassword(L.T("password.profile_title", ("name", p.Name)),
                    L.T("password.set_elsewhere_hint"),
                    pw => (sharedKey = ProfileVault.Unlock(shared, pw)) == null ? L.T("password.wrong") : null) != null)
                await EncryptAsync(p, () => (shared, sharedKey!));
            return;
        }
        var password = await dialogs.AskNewPassword(L.T("password.for_profile_title", ("name", p.Name)),
            L.T("password.set_hint"));
        if (password == null) return;
        await EncryptAsync(p, () => ProfileVault.Create(password));
    }

    private async Task EncryptAsync(ProfileInfo p, Func<(ProfileCrypto Crypto, byte[] PrivateKey)> create)
    {
        (string Title, string Text)? problem = null;
        if (!await App.RunAloneAsync(async () => problem = await EncryptCoreAsync(p, create))) return;
        BackgroundProfiles.Refresh(); // the password was not set: the profile's background notifications work again
        changed();
        if (problem is { } said && !App.IsExiting) await dialogs.Info(said.Title, said.Text);
    }

    /// <returns>What failed; null: all is well.</returns>
    private static async Task<(string Title, string Text)?> EncryptCoreAsync(ProfileInfo p, Func<(ProfileCrypto Crypto, byte[] PrivateKey)> create)
    {
        if (p.HasPassword || !Session.Config.Profiles.Contains(p)) return null; // changed while the password was typed
        byte[]? key = null;
        var current = p == Session.Profile;
        (string Title, string Text)? problem = null;
        try
        {
            await SyncHub.PauseAsync();
            if (current) await App.CloseProfileForEditAsync();
            // The profile worked in the background (notifications): its engine must release the folder before encryption.
            else
            {
                await BackgroundProfiles.StopAsync(p.Id);
                await OtherProfiles.CloseAsync(p, forEdit: true); // and its tabs in windows of this profile too
            }
            // A session of a previous password that never got written must not overwrite the new data.vault later.
            VaultFiles.DiscardPending(p.Id);
            (var crypto, key) = await Task.Run(create);
            var priv = key;
            // 1. Encrypt and verify. The open data is not touched yet.
            await Task.Run(() => PasswordChange.Seal(p, crypto, priv));
            // 2. Keys go to config.json, at once and with verification.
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
            // URLs of its tabs saved in windows of other profiles do not stay open either.
            SaveQueue.Flush();
            var others = Session.Config.Profiles.Where(o => o != p && !o.HasPassword && o != Session.Profile).Select(o => o.Id).ToList();
            await Task.Run(() => OtherProfileTabs.Forget(p.Id, others));
            // 3. Only now delete the open data. If deletion fails, we must not stay silent: the user believes it cannot be read without the password.
            if (!await Task.Run(() => PasswordChange.Finish(p)))
                problem = (L.T("password.open_copies_title"), L.T("password.open_copies_text", ("name", p.Name)));
        }
        catch (Exception ex)
        {
            PrivateJournal.LogGeneral("Profile was not encrypted", ex);
            problem = (L.T("password.encrypt_failed_title"), ex.Message + (p.HasPassword ? "" : "\n\n" + L.T("password.still_without_password")));
            if (!p.HasPassword && ex is not UnsureException) await Task.Run(() => PasswordChange.Settle(p));
        }
        await ReopenAsync(p, current, key);
        return problem;
    }

    /// <summary>Settings were not written and what is on disk is unknown: the next launch removes extra copies after reading them.</summary>
    private sealed class UnsureException(Exception inner) : Exception(inner.Message, inner);

    /// <summary>Changes the settings and writes them to disk at once; if writing fails, restores them.</summary>
    private static void Commit(Action change, Action undo)
    {
        change();
        try { Store.SaveChecked(Session.Config); }
        catch (Exception ex)
        {
            undo();
            // The error may have come after the file was replaced: disk must match memory.
            try { Store.SaveChecked(Session.Config); }
            catch { throw new UnsureException(ex); }
            throw;
        }
    }

    /// <summary>The profile was open: open it again as it became; if it does not open, the main one. Not needed when the program is closing. The key is wiped.</summary>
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

    /// <summary>Change the password: the private key is encrypted with the new one; if config.json is not written, the old one stays.</summary>
    private async void Change(ProfileInfo p)
    {
        var key = await App.AskKeyAsync(p, L.T("password.change_title", ("name", p.Name)), L.T("password.change_hint"));
        if (key == null) return;
        try
        {
            var password = await dialogs.AskNewPassword(L.T("password.new_for_profile_title", ("name", p.Name)), "");
            if (password == null) return;
            var old = p.Crypto!;
            var updated = new ProfileCrypto { PublicKey = old.PublicKey };
            await Task.Run(() => ProfileVault.Rewrap(updated, key, password));
            p.Crypto = updated;
            try { Store.SaveChecked(Session.Config); }
            catch (Exception ex)
            {
                p.Crypto = old;
                await dialogs.Info(L.T("password.not_changed_title"), L.T("password.not_changed_text", ("error", ex.Message)));
            }
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            await dialogs.Info(L.T("password.not_changed_title"), ex.Message);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public async void Remove(ProfileInfo p)
    {
        if (!p.HasPassword || App.IsSwitching) return;
        var key = await App.AskKeyAsync(p, L.T("password.remove_title", ("name", p.Name)),
            L.T("password.remove_hint"));
        if (key == null) return;
        string? problem = null;
        if (!await App.RunAloneAsync(async () => problem = await RemoveCoreAsync(p, key)))
        {
            CryptographicOperations.ZeroMemory(key);
            return;
        }
        BackgroundProfiles.Refresh();
        changed();
        if (problem != null && !App.IsExiting) await dialogs.Info(L.T("password.remove_failed_title"), problem);
    }

    private static async Task<string?> RemoveCoreAsync(ProfileInfo p, byte[] key)
    {
        var current = p == Session.Profile;
        string? problem = null;
        try
        {
            if (p.Crypto is not { } crypto || !Session.Config.Profiles.Contains(p)) return null; // changed while the password was typed
            await SyncHub.PauseAsync();
            if (current) await App.CloseProfileForEditAsync();
            else await OtherProfiles.CloseAsync(p, forEdit: true); // open as tabs: they close, the folder is sealed
            // And the folders of past launches: without a password they would be considered nobody's and deleted.
            var (publicKey, stamp) = (Convert.FromBase64String(crypto.PublicKey), p.CreatedUtc);
            if (!await ProfileSealing.EnsureAsync(p)
                || !await Task.Run(() => ProfileRecovery.SealLeftovers(p.Id, publicKey, stamp, TimeSpan.FromSeconds(10))))
                throw new IOException(L.T("password.remove_not_sealed"));
            // 1. Decrypt into open folders and verify. The encrypted data stays for now.
            await Task.Run(() => PasswordChange.Unseal(p, key));
            // 2. config.json without keys, at once and with verification.
            Commit(() => p.Crypto = null, () => p.Crypto = crypto);
            // 3. Only now delete the encrypted data.
            await Task.Run(() => PasswordChange.Finish(p));
        }
        catch (Exception ex)
        {
            PrivateJournal.LogGeneral("Profile password was not removed", ex);
            problem = ex.Message + (p.HasPassword ? "\n\n" + L.T("password.still_with_password") : "");
            // A password-protected profile must not leave open copies.
            if (p.HasPassword && ex is not UnsureException) await Task.Run(() => PasswordChange.Settle(p));
        }
        finally { await ReopenAsync(p, current, key); }
        return problem;
    }
}
