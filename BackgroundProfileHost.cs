namespace MyBrowser;

public partial class MainWindow
{
    /// <summary>Остановить фоновые уведомления профиля (null — всех профилей).</summary>
    private static Task BackgroundStopAsync(string? id) => Task.CompletedTask;

    /// <summary>Запустить фоновые уведомления для профилей, где они включены (кроме открытого).</summary>
    private void BackgroundRefresh() { }
}
