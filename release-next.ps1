# Сборка новой версии на WinUI 3 (папка Next, план — docs/WINUI3_PLAN.md) в publish-next и запуск именно её.
# Запуск:  powershell -ExecutionPolicy Bypass -File release-next.ps1
#
# Те же правила, что у release.ps1:
#  1. Запущенную новую версию закрываем ШТАТНО (MyBrowser.Next.exe --exit) — никогда не taskkill /F.
#  2. Последняя цифра <Version> в Next\MyBrowser.Next.csproj +1, затем dotnet publish в publish-next\.
#  3. Запуск через explorer.exe, а не напрямую: из песочницы агента программа увидела бы подменённую копию AppData.
# Старую версию (MyBrowser.exe) скрипт не трогает: обе работают параллельно, у новой — своя копия данных (MyBrowser.Next).

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$publish = Join-Path $root 'publish-next'
$exe = Join-Path $publish 'MyBrowser.Next.exe'
$processName = 'MyBrowser.Next'

function Get-AppProcesses {
    Get-Process $processName -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path -like "$publish*" }
}

# 1. Штатно закрыть запущенную новую версию
if (Get-Process $processName -ErrorAction SilentlyContinue) {
    Write-Host 'Закрываю запущенную новую версию штатно (--exit)...'
    if (Test-Path $exe) { & $exe --exit | Out-Null }
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Process $processName -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
    if (Get-Process $processName -ErrorAction SilentlyContinue) {
        Write-Error 'Новая версия не закрылась сама. Закройте её окно и запустите скрипт снова. Принудительно не закрываю.'
    }
    # Даём браузерному движку дописать данные и выйти.
    $deadline = (Get-Date).AddSeconds(20)
    while ((Get-CimInstance Win32_Process -Filter "name='msedgewebview2.exe'" | Where-Object { $_.CommandLine -like '*MyBrowser.Next*' }) -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
    }
}

# 2. Версия и сборка
$csproj = Join-Path $root 'Next\MyBrowser.Next.csproj'
$projectText = [System.IO.File]::ReadAllText($csproj)
$versionMatch = [regex]::Match($projectText, '<Version>(\d+)\.(\d+)\.(\d+)</Version>')
if (-not $versionMatch.Success) { Write-Error 'В Next\MyBrowser.Next.csproj нет <Version>X.Y.Z</Version>.' }
$version = '{0}.{1}.{2}' -f $versionMatch.Groups[1].Value, $versionMatch.Groups[2].Value, ([int]$versionMatch.Groups[3].Value + 1)
$utf8 = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($csproj, $projectText.Replace($versionMatch.Value, "<Version>$version</Version>"), $utf8)

Write-Host "Собираю новую версию $version в publish-next..."
Push-Location $root
try {
    dotnet publish Next\MyBrowser.Next.csproj -c Release -r win-x64 --self-contained false -o publish-next
    if ($LASTEXITCODE -ne 0) {
        [System.IO.File]::WriteAllText($csproj, $projectText, $utf8)
        Write-Error "Сборка не удалась (код $LASTEXITCODE). Версия осталась прежней."
    }
}
finally { Pop-Location }

# 3. Запуск вне песочницы
Write-Host 'Запускаю publish-next\MyBrowser.Next.exe...'
Start-Process explorer.exe -ArgumentList "`"$exe`""
$deadline = (Get-Date).AddSeconds(20)
while (-not (Get-AppProcesses) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
if (-not (Get-AppProcesses)) { Write-Error 'Новая версия не запустилась.' }
Write-Host "Готово: новая версия $version собрана и запущена."
