using System.Security.Cryptography;

namespace MyBrowser;

/// <summary>
/// Открытый сейчас профиль с паролем: расшифрованные файлы, рабочая папка движка и ключ. Кем бы он ни был открыт — самим окном или вкладкой в окне
/// другого профиля, — он один: открыть второй, пока жив первый, нельзя, иначе две рабочие папки писались бы врозь и одна затёрла бы другую.
/// Вкладки уступают его окну целиком (профиль сделали основным), второй распаковки нет. Кончается всегда одинаково — <see cref="ProfileSealing.Start"/>.
/// Зовётся из потока интерфейса.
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
    /// Начинает распаковку движка профиля; файлы уже расшифрованы (<see cref="ProfileSealing.OpenFilesAsync"/>). Дальше отвечает только этот объект:
    /// вызвавший обязан дойти до <see cref="ProfileSealing.Start"/>. Свою копию ключа вызвавший затирает сам.
    /// </summary>
    public static OpenedVault Open(ProfileInfo p, VaultFiles files, byte[] key)
    {
        if (Opened.ContainsKey(p.Id)) throw new InvalidOperationException("Профиль с паролем уже открыт.");
        return Opened[p.Id] = new OpenedVault(p, files, key);
    }

    /// <summary>Все открытые: выход из программы не кончается, пока каждый не запечатан.</summary>
    public static List<OpenedVault> All => Opened.Values.ToList();

    public static bool IsOpen(string id) => Opened.ContainsKey(id);

    /// <summary>Копия ключа (затереть после использования); null — уже забыт.</summary>
    public byte[]? CopyKey() => _key?.ToArray();

    /// <summary>Ключ больше не нужен: дальше данные только пишутся, а для этого хватает открытого ключа.</summary>
    public void ForgetKey()
    {
        if (_key != null) CryptographicOperations.ZeroMemory(_key);
        _key = null;
    }

    /// <summary>Данные вернулись из копии, спасённой после падения, и об этом ещё не сказали.</summary>
    public bool TellRecovered() => Work.Recovered && !_told && (_told = true);

    /// <summary>Закрывается. false — это уже сделано: запечатывает кто-то один.</summary>
    internal bool End()
    {
        if (_ended) return false;
        _ended = true;
        ForgetKey();
        if (Opened.GetValueOrDefault(Profile.Id) == this) Opened.Remove(Profile.Id);
        return true;
    }
}
