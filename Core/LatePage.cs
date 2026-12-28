namespace MyBrowser;

/// <summary>Страница, которую перестали ждать: движок может ответить и позже, когда на её месте уже ошибка или пустота.</summary>
public static class LatePage
{
    /// <summary>
    /// Ждёт запоздавшую страницу без предела. true — она подключилась и всё ещё нужна; false — её закрыли раньше или, пока ждали, она стала не нужна.
    /// Ожидание ничего не держит: ни папку движка, ни сам движок.
    /// </summary>
    /// <param name="stillNeeded">Спрашивается один раз, когда страница подключилась; о закрытой не спрашивается.</param>
    public static async Task<bool> ArrivedAsync(Task connected, Task gone, Func<bool> stillNeeded)
    {
        await Task.WhenAny(connected, gone);
        return connected.IsCompletedSuccessfully && !gone.IsCompleted && stillNeeded();
    }
}
