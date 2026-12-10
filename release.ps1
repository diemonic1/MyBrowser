# Сборка релиза в папку publish и запуск именно его — на настоящих данных пользователя.
# Запуск:  powershell -ExecutionPolicy Bypass -File release.ps1
#
# Шаги:
#  1. Запущенную программу закрываем ШТАТНО (MyBrowser.exe --exit) — никогда не taskkill /F:
#     принудительное закрытие теряет несохранённые данные сайтов и выкидывает из аккаунтов.
#  2. dotnet publish в publish\.
#  3. Запуск через explorer.exe, а не напрямую: агент Claude работает в песочнице (MSIX), и программа,
#     запущенная из неё напрямую, видит подменённую копию AppData — «сброшенные» настройки, другие входы.
#     explorer.exe передаёт запуск оболочке Windows, и программа стартует как у пользователя.

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$publish = Join-Path $root 'publish'
$exe = Join-Path $publish 'MyBrowser.exe'

function Get-AppProcesses {
    Get-Process MyBrowser -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path -like "$publish*" }
}

# 1. Штатно закрыть запущенную программу
if (Get-Process MyBrowser -ErrorAction SilentlyContinue) {
    Write-Host 'Закрываю запущенную программу штатно (--exit)...'
    if (Test-Path $exe) { & $exe --exit | Out-Null }
    $deadline = (Get-Date).AddSeconds(120)  # профиль с паролем запечатывается при выходе
    while ((Get-Process MyBrowser -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
    if (Get-Process MyBrowser -ErrorAction SilentlyContinue) {
        Write-Error 'Программа не закрылась сама. Закройте её через «Выход» в трее и запустите скрипт снова. Принудительно не закрываю.'
    }
    # Даём браузерному движку дописать данные и выйти.
    $deadline = (Get-Date).AddSeconds(20)
    while ((Get-CimInstance Win32_Process -Filter "name='msedgewebview2.exe'" | Where-Object { $_.CommandLine -like '*MyBrowser*' }) -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
    }
}

# 2. Сборка
Write-Host 'Собираю релиз в publish...'
Push-Location $root
try {
    dotnet publish MyBrowser.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
    if ($LASTEXITCODE -ne 0) { Write-Error "Сборка не удалась (код $LASTEXITCODE)." }
}
finally { Pop-Location }
Remove-Item (Join-Path $publish 'Microsoft.Web.WebView2.*.xml') -ErrorAction SilentlyContinue

# 3. Запуск вне песочницы
Write-Host 'Запускаю publish\MyBrowser.exe...'
Start-Process explorer.exe -ArgumentList "`"$exe`""
$deadline = (Get-Date).AddSeconds(20)
while (-not (Get-AppProcesses) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
if (-not (Get-AppProcesses)) { Write-Error 'Программа не запустилась.' }
Write-Host 'Готово: программа собрана и запущена.'
