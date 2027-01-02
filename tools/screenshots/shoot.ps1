# Takes the screenshots of MyBrowser on invented data, with the English interface:
#   SK1 the start page, SK2 Telegram opened from the sidebar, SK3 the edge panel over the desktop, SK4 Telegram opened from the edge panel,
#   SK5 the notifications with Liquid Glass and the device name of sync at the top right, SK6 the profile menu and tabs of several profiles and incognito in one window.
# Run:  tools\screenshots\make-screenshots.bat   or   powershell -ExecutionPolicy Bypass -File tools\screenshots\shoot.ps1 [-Out folder]
#
# It builds a separate program, MyBrowserDemo.exe (configuration "Demo", src\Demo), which has its own temporary data folder and no network. It opens its
# windows for about 30 seconds, captures them itself and exits. The real MyBrowser may be running: neither it nor its data is touched.
# Do not click during the shooting: a click elsewhere closes the app popup.
param([string]$Out, [switch]$NoBuild)

$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot)
if (-not $Out) { $Out = Join-Path $root 'screenshots' }
$build = Join-Path $root 'src\obj\publish-demo'
$exe = Join-Path $build 'MyBrowserDemo.exe'
$names = 'SK1', 'SK2', 'SK3', 'SK4', 'SK5', 'SK6'

if (-not $NoBuild) {
    Write-Host 'Building the demo version...'
    dotnet publish (Join-Path $root 'src\MyBrowser.csproj') -c Demo -r win-x64 --self-contained false -o $build -v quiet -nologo
    if ($LASTEXITCODE -ne 0) { throw "The build failed (code $LASTEXITCODE)." }
}

$work = Join-Path ([System.IO.Path]::GetTempPath()) ('MyBrowserDemo-' + [guid]::NewGuid().ToString('N'))
$shots = Join-Path $work 'shots'
New-Item -ItemType Directory -Force $shots | Out-Null
$process = $null
try {
    Write-Host 'Taking the screenshots, do not touch the mouse for about 30 seconds...'
    $env:MYBROWSER_DEMO_DATA = Join-Path $work 'data'
    $env:MYBROWSER_DEMO_OUT = $shots
    $process = Start-Process $exe -PassThru
    $finished = $process.WaitForExit(90000)
    $failure = Join-Path $shots 'error.txt'
    if (Test-Path $failure) { throw [System.IO.File]::ReadAllText($failure) }
    if (-not (Test-Path (Join-Path $shots 'done'))) {
        $log = Join-Path $work 'data\Roaming\MyBrowser\errors.log'
        if (Test-Path $log) { Write-Host ([System.IO.File]::ReadAllText($log)) }
        if (-not $finished) { throw 'The demo version did not finish in 90 seconds.' }
        throw "The demo version closed without screenshots (code $($process.ExitCode))."
    }
    foreach ($n in $names) { if (-not (Test-Path (Join-Path $shots "$n.png"))) { throw "$n.png was not made." } }

    # The old screenshots are replaced only when all the new ones are ready.
    New-Item -ItemType Directory -Force $Out | Out-Null
    foreach ($n in $names) { Copy-Item (Join-Path $shots "$n.png") (Join-Path $Out "$n.png") -Force }
    Write-Host "Saved $($names.Count) screenshots to $Out."
}
finally {
    Remove-Item Env:MYBROWSER_DEMO_DATA, Env:MYBROWSER_DEMO_OUT -ErrorAction SilentlyContinue
    # Only the demo copy started above: its data is invented and is deleted right away.
    if ($process -and -not $process.HasExited) { Stop-Process -Id $process.Id -Force }
    # The engine releases its files a moment after the program exits.
    for ($i = 0; $i -lt 20 -and (Test-Path $work); $i++) {
        try { Remove-Item $work -Recurse -Force -ErrorAction Stop } catch { Start-Sleep -Milliseconds 500 }
    }
    if (Test-Path $work) { Write-Warning "The temporary folder could not be deleted: $work" }
}
