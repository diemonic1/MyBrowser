# Старая версия MyBrowser на WPF

Хранится для истории и сверки (что было в старой версии, как это работало). В основную сборку **не входит**.
Основная программа — WinUI 3 в корне репозитория (`MyBrowser.csproj`, `release.ps1`).

Общее ядро (`../Core`) и картинки (`../Assets`) — те же, что у новой версии.

Собрать отдельно (в `publish-legacy`, не трогая `publish`):

```powershell
dotnet publish Legacy\MyBrowser.csproj -c Release -r win-x64 --self-contained false -o publish-legacy
```

Запускать только через `explorer.exe`, и не вместе с основной программой: данные (`%APPDATA%\MyBrowser`) общие,
а мьютекс одноэкземплярности — тот же, так что запущенная новая версия просто покажет своё окно.
Резервная копия данных на момент переезда — `%APPDATA%\MyBrowser.backup-wpf` и `%LOCALAPPDATA%\MyBrowser.backup-wpf`.
