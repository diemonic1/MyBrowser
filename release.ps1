# Сборка MyBrowser (WinUI 3) в папку publish и запуск именно его — на настоящих данных пользователя.
# Запуск:  powershell -ExecutionPolicy Bypass -File release.ps1
#
# Правила:
#  1. Запущенную программу закрываем ШТАТНО (MyBrowser.exe --exit) — никогда не taskkill /F.
#  2. Последняя цифра <Version> в MyBrowser.csproj +1, затем dotnet publish в obj\publish-new; удалась — готовое
#     заменяет собой publish\MyBrowser.exe и папку publish\app (раскладка — Layout.targets), поэтому старые файлы не копятся.
#  3. Запуск через explorer.exe, а не напрямую: из песочницы агента программа увидела бы подменённую копию AppData.
# Программа — WinUI 3. Старая версия на WPF лежит в Legacy/ (в сборку не входит; собирается отдельно, см. Legacy/README.md).

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$publish = Join-Path $root 'publish'
$exe = Join-Path $publish 'MyBrowser.exe'
$app = Join-Path $publish 'app'
$fresh = Join-Path $root 'obj\publish-new'
$processName = 'MyBrowser'

function Get-AppProcesses {
    Get-Process $processName -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path -like "$publish*" }
}

# 1. Штатно закрыть запущенную программу
if (Get-Process $processName -ErrorAction SilentlyContinue) {
    Write-Host 'Закрываю запущенную программу штатно (--exit)...'
    if (Test-Path $exe) { & $exe --exit | Out-Null }
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Process $processName -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
    if (Get-Process $processName -ErrorAction SilentlyContinue) {
        Write-Error 'Программа не закрылась сама. Закройте её окно и запустите скрипт снова. Принудительно не закрываю.'
    }
    # Даём браузерному движку дописать данные и выйти.
    $deadline = (Get-Date).AddSeconds(20)
    while ((Get-CimInstance Win32_Process -Filter "name='msedgewebview2.exe'" | Where-Object { $_.CommandLine -like '*MyBrowser*' }) -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
    }
}

# 2. Версия и сборка
$csproj = Join-Path $root 'MyBrowser.csproj'
$projectText = [System.IO.File]::ReadAllText($csproj)
$versionMatch = [regex]::Match($projectText, '<Version>(\d+)\.(\d+)\.(\d+)</Version>')
if (-not $versionMatch.Success) { Write-Error 'В MyBrowser.csproj нет <Version>X.Y.Z</Version>.' }
$version = '{0}.{1}.{2}' -f $versionMatch.Groups[1].Value, $versionMatch.Groups[2].Value, ([int]$versionMatch.Groups[3].Value + 1)
$utf8 = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($csproj, $projectText.Replace($versionMatch.Value, "<Version>$version</Version>"), $utf8)

Write-Host "Собираю программу $version в publish..."
Push-Location $root
try {
    if (Test-Path $fresh) { Remove-Item $fresh -Recurse -Force }
    dotnet publish MyBrowser.csproj -c Release -r win-x64 --self-contained false -o $fresh
    if ($LASTEXITCODE -ne 0) {
        [System.IO.File]::WriteAllText($csproj, $projectText, $utf8)
        Write-Error "Сборка не удалась (код $LASTEXITCODE). Версия осталась прежней."
    }
}
finally { Pop-Location }
if (-not (Test-Path (Join-Path $fresh 'MyBrowser.exe')) -or -not (Test-Path (Join-Path $fresh 'app\MyBrowser.dll'))) {
    Write-Error 'Сборка прошла, но в ней нет MyBrowser.exe или app\MyBrowser.dll. Папка publish не тронута.'
}
New-Item -ItemType Directory -Force $publish | Out-Null
if (Test-Path $app) { Remove-Item $app -Recurse -Force }
Move-Item (Join-Path $fresh 'app') $app
Move-Item (Join-Path $fresh 'MyBrowser.exe') $exe -Force

# 3. Запуск вне песочницы
Write-Host 'Запускаю publish\MyBrowser.exe...'
Start-Process explorer.exe -ArgumentList "`"$exe`""
$deadline = (Get-Date).AddSeconds(20)
while (-not (Get-AppProcesses) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
if (-not (Get-AppProcesses)) { Write-Error 'Программа не запустилась.' }
Write-Host "Готово: программа $version собрана и запущена."
