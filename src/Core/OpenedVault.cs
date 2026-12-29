using System.Security.Cryptography;

namespace MyBrowser;

/// <summary>
/// The password-protected profile open now: decrypted files, engine work folder and key. Whoever opened it, the window itself or a tab in the window of
/// another profile, there is only one: a second cannot be opened while the first is alive, otherwise two work folders would be written separately and one would overwrite the other.
/// Tabs yield it to the window entirely (the profile was made the main one), there is no second unpacking. It always ends the same way: <see cref="ProfileSealing.Start"/>.
/// Called from the UI thread.
/// </summary>
public sealed class OpenedVault
{
    private static readonly Dictionary<string, OpenedVault> Opened = new();
    private byte[]? _key;
    private bool _ended, _told;

    public ProfileInfo Profile { get; }
    public VaultFiles Files { get; }
    public WorkFolder Work { get; }

    private OpenedVault(ProfileInfo p, VaultFiles files, byte[] key)
    {
        (Profile, Files) = (p, files);
        Work = ProfileSealing.Unpack(p, key);
        _key = key.ToArray();
    }

    /// <summary>
    /// Starts unpacking the profile's engine; the files are already decrypted (<see cref="ProfileSealing.OpenFilesAsync"/>). From then on only this object is responsible:
    /// the caller must get to <see cref="ProfileSealing.Start"/>. The caller wipes its own copy of the key.
    /// </summary>
    public static OpenedVault Open(ProfileInfo p, VaultFiles files, byte[] key)
    {
        if (Opened.ContainsKey(p.Id)) throw new InvalidOperationException(L.T("profiles.already_open"));
        return Opened[p.Id] = new OpenedVault(p, files, key);
    }

    /// <summary>All open ones: the program does not finish exiting until each is sealed.</summary>
    public static List<OpenedVault> All => Opened.Values.ToList();

    public static bool IsOpen(string id) => Opened.ContainsKey(id);

    /// <summary>A copy of the key (wipe after use); null: already forgotten.</summary>
    public byte[]? CopyKey() => _key?.ToArray();

    /// <summary>The key is no longer needed: from now on data is only written, and the public key is enough for that.</summary>
    public void ForgetKey()
    {
        if (_key != null) CryptographicOperations.ZeroMemory(_key);
        _key = null;
    }

    /// <summary>The data was returned from a copy rescued after a crash, and this has not been told yet.</summary>
    public bool TellRecovered() => Work.Recovered && !_told && (_told = true);

    /// <summary>Closing. false: already done, only one does the sealing.</summary>
    internal bool End()
    {
        if (_ended) return false;
        _ended = true;
        ForgetKey();
        if (Opened.GetValueOrDefault(Profile.Id) == this) Opened.Remove(Profile.Id);
        return true;
    }
}
