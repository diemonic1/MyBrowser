namespace MyBrowser;

/// <summary>
/// Какие расширения работают в инкогнито: включённые в открытом профиле, с галочкой «Разрешить в режиме инкогнито». У сессии свой движок и
/// свой список состояний — в состояния профиля она ничего не пишет.
/// </summary>
public static class IncognitoExtensions
{
    /// <param name="forbids">Расширение само запрещает инкогнито (<see cref="ManifestInfo.ForbidsIncognito"/>).</param>
    public static bool IsAllowed(ExtensionProfileState? state, bool forbids) => state is { Enabled: true, Hidden: false, Incognito: true } && !forbids;

    /// <summary>
    /// Есть ли чему работать: от этого зависит, как сессия хранит страницы (<see cref="IncognitoFolders.Choose"/>). Все расширения отключены
    /// переключателем менеджера — нечему.
    /// </summary>
    /// <param name="profile">Открытый профиль; null — профиля сейчас нет.</param>
    /// <param name="forbids">По id расширения библиотеки; null — расширения в библиотеке нет.</param>
    public static bool AnyAllowed(ProfileData? profile, Func<string, bool?> forbids) =>
        profile is { ExtensionsPaused: false } && profile.Extensions.Any(x => forbids(x.Key) is { } f && IsAllowed(x.Value, f));

    /// <summary>Что должно быть в заготовке инкогнито профиля: разрешённые расширения и их нынешние копии.</summary>
    /// <param name="folderOf">Копия расширения в библиотеке (<see cref="ExtensionEntry.Folder"/>); null — расширения в библиотеке нет.</param>
    public static Dictionary<string, string> Wanted(ProfileData profile, Func<string, bool?> forbids, Func<string, string?> folderOf)
    {
        var wanted = new Dictionary<string, string>();
        foreach (var (id, state) in profile.Extensions)
            if (forbids(id) is { } f && IsAllowed(state, f) && folderOf(id) is { } folder) wanted[id] = folder;
        return wanted;
    }

    /// <summary>
    /// Приводит состояния сессии к профилю: разрешённые включены, остальные из движка убираются вместе с данными. Какая копия расширения
    /// загружена (<see cref="ExtensionProfileState.Folder"/>), сессия помнит сама.
    /// </summary>
    /// <param name="profile">Открытый профиль; null — профиля сейчас нет, не разрешено ничего.</param>
    /// <returns>Что-то поменялось.</returns>
    public static bool Apply(Dictionary<string, ExtensionProfileState> session, ProfileData? profile, Func<string, bool?> forbids)
    {
        var changed = false;
        foreach (var id in session.Keys.Concat(profile?.Extensions.Keys.AsEnumerable() ?? []).ToHashSet())
        {
            var allowed = forbids(id) is { } f && IsAllowed(profile?.Extensions.GetValueOrDefault(id), f);
            if (!session.TryGetValue(id, out var state))
            {
                if (!allowed) continue;
                session[id] = state = new ExtensionProfileState { Hidden = true };
            }
            if (state.Enabled == allowed && state.Hidden != allowed) continue;
            state.Enabled = allowed;
            state.Hidden = !allowed;
            changed = true;
        }
        return changed;
    }
}
