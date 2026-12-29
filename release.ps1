# Builds MyBrowser (WinUI 3) into the publish folder and launches exactly that build, on the user's real data.
# Run:  powershell -ExecutionPolicy Bypass -File release.ps1
#
# Rules:
#  1. A running program is closed THE REGULAR WAY (MyBrowser.exe --exit), never with taskkill /F.
#  2. The last number of <Version> in src\MyBrowser.csproj +1, then dotnet publish into src\obj\publish-new; if it succeeded, the result
#     replaces publish\MyBrowser.exe and the publish\app folder (layout: src\Layout.targets), so old files do not pile up.
#  3. Launch through explorer.exe, not directly: from the agent's sandbox the program would see a substituted copy of AppData.
# The program is WinUI 3. The old WPF version is in Legacy/ (not part of the build; built separately, see Legacy/README.md).

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$publish = Join-Path $root 'publish'
$exe = Join-Path $publish 'MyBrowser.exe'
$app = Join-Path $publish 'app'
$fresh = Join-Path $root 'src\obj\publish-new'
$processName = 'MyBrowser'

function Get-AppProcesses {
    Get-Process $processName -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path -like "$publish*" }
}

# 1. Close the running program the regular way
if (Get-Process $processName -ErrorAction SilentlyContinue) {
    Write-Host 'Closing the running program the regular way (--exit)...'
    if (Test-Path $exe) { & $exe --exit | Out-Null }
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Process $processName -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
    if (Get-Process $processName -ErrorAction SilentlyContinue) {
        Write-Error 'The program did not close by itself. Close its window and run the script again. It will not be closed forcibly.'
    }
    # Let the browser engine finish writing its data and exit.
    $deadline = (Get-Date).AddSeconds(20)
    while ((Get-CimInstance Win32_Process -Filter "name='msedgewebview2.exe'" | Where-Object { $_.CommandLine -like '*MyBrowser*' }) -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
    }
}

# 2. Version and build
$csproj = Join-Path $root 'src\MyBrowser.csproj'
$projectText = [System.IO.File]::ReadAllText($csproj)
$versionMatch = [regex]::Match($projectText, '<Version>(\d+)\.(\d+)\.(\d+)</Version>')
if (-not $versionMatch.Success) { Write-Error 'MyBrowser.csproj has no <Version>X.Y.Z</Version>.' }
$version = '{0}.{1}.{2}' -f $versionMatch.Groups[1].Value, $versionMatch.Groups[2].Value, ([int]$versionMatch.Groups[3].Value + 1)
$utf8 = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($csproj, $projectText.Replace($versionMatch.Value, "<Version>$version</Version>"), $utf8)

Write-Host "Building the program $version into publish..."
Push-Location $root
try {
    if (Test-Path $fresh) { Remove-Item $fresh -Recurse -Force }
    dotnet publish $csproj -c Release -r win-x64 --self-contained false -o $fresh
    if ($LASTEXITCODE -ne 0) {
        [System.IO.File]::WriteAllText($csproj, $projectText, $utf8)
        Write-Error "The build failed (code $LASTEXITCODE). The version stayed the same."
    }
}
finally { Pop-Location }
if (-not (Test-Path (Join-Path $fresh 'MyBrowser.exe')) -or -not (Test-Path (Join-Path $fresh 'app\MyBrowser.dll'))) {
    Write-Error 'The build passed, but it has no MyBrowser.exe or app\MyBrowser.dll. The publish folder is untouched.'
}
New-Item -ItemType Directory -Force $publish | Out-Null
if (Test-Path $app) { Remove-Item $app -Recurse -Force }
Move-Item (Join-Path $fresh 'app') $app
Move-Item (Join-Path $fresh 'MyBrowser.exe') $exe -Force

# 3. Launch outside the sandbox
Write-Host 'Launching publish\MyBrowser.exe...'
Start-Process explorer.exe -ArgumentList "`"$exe`""
$deadline = (Get-Date).AddSeconds(20)
while (-not (Get-AppProcesses) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
if (-not (Get-AppProcesses)) { Write-Error 'The program did not start.' }
Write-Host "Done: the program $version is built and running."
