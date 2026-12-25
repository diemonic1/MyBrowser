# Проверяет, живы ли внешние сервисы, к которым привязана программа: перевод, подсказки, поиск по картинке, погода, расширения и другие.
# Запуск:  powershell -ExecutionPolicy Bypass -File check-services.ps1
# Сам MyBrowser не запускается и не закрывается, данные пользователя не трогаются. Код выхода: 0 — всё работает, 1 — есть сбои, 2 — что-то не удалось проверить.
$project = Join-Path $PSScriptRoot 'Tests\MyBrowser.Tests.csproj'
$build = dotnet build $project -c Release -v quiet -nologo 2>&1
if ($LASTEXITCODE -ne 0) {
    $build | Write-Host
    Write-Host 'Проверка не собралась: это ошибка в коде, а не в сервисах.' -ForegroundColor Red
    exit 3
}
dotnet run --project $project -c Release --no-build
exit $LASTEXITCODE
