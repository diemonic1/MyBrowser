# Ordinary tests of the Windows version: program logic without network and without windows, on temporary folders.
# Run:              powershell -ExecutionPolicy Bypass -File run-tests.ps1
# Only a part:      powershell -ExecutionPolicy Bypass -File run-tests.ps1 Bookmark      (by class name, see tests/UnitTests)
# MyBrowser itself is not started or closed, user data is not touched. Exit code: 0 = all passed, 1 = some failed, 3 = did not build.
param([string]$Filter)

try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }
$project = Join-Path $PSScriptRoot 'tests\UnitTests\MyBrowser.UnitTests.csproj'
Write-Host 'Building the tests...'
$build = dotnet build $project -c Release -v quiet -nologo 2>&1
if ($LASTEXITCODE -ne 0) {
    $build | ForEach-Object { Write-Host $_ }
    Write-Host 'The tests did not build: an error in the code, the list is above.' -ForegroundColor Red
    exit 3
}

$results = Join-Path ([System.IO.Path]::GetTempPath()) ('MyBrowser.TestResults-' + [guid]::NewGuid().ToString('N'))
$arguments = @('test', $project, '-c', 'Release', '--no-build', '-nologo', '-v', 'quiet', '--logger', 'trx;LogFileName=r.trx', '--results-directory', $results,
    '--blame-hang-timeout', '2m', '--blame-hang-dump-type', 'none') # a test stuck in a loop does not hold the run forever
if ($Filter) { $arguments += @('--filter', "FullyQualifiedName~$Filter") }
$log = & dotnet @arguments 2>&1
$code = $LASTEXITCODE
$file = Join-Path $results 'r.trx'
if (-not (Test-Path $file)) {
    $log | ForEach-Object { Write-Host $_ }
    Write-Host 'The tests did not start or one of them hung (the limit is 2 minutes): details are above.' -ForegroundColor Red
    exit 3
}
$trx = New-Object System.Xml.XmlDocument
$trx.Load($file)
Remove-Item $results -Recurse -Force -ErrorAction SilentlyContinue

$classes = @{}
foreach ($t in $trx.TestRun.TestDefinitions.UnitTest) { $classes[$t.id] = $t.TestMethod.className.Split('.')[-1] }
$all = @($trx.TestRun.Results.UnitTestResult)
if ($all.Count -eq 0 -or $null -eq $all[0]) {
    Write-Host "There are no tests named '$Filter'." -ForegroundColor Red
    exit 3
}
$failed = @($all | Where-Object { $_.outcome -eq 'Failed' })
foreach ($g in $all | Group-Object { $classes[$_.testId] } | Sort-Object Name) {
    $bad = @($g.Group | Where-Object { $_.outcome -eq 'Failed' }).Count
    if ($bad) { Write-Host ('  FAILED {0,-20} {1} of {2}' -f $g.Name, $bad, $g.Count) -ForegroundColor Red }
    else { Write-Host ('  OK     {0,-20} {1}' -f $g.Name, $g.Count) -ForegroundColor Green }
}
foreach ($f in $failed) {
    Write-Host ''
    Write-Host ('FAILED: {0} → {1}' -f $classes[$f.testId], $f.testName) -ForegroundColor Red
    Write-Host ($f.Output.ErrorInfo.Message)
    $place = [regex]::Match([string]$f.Output.ErrorInfo.StackTrace, '[^\\]+\.cs:line \d+')
    if ($place.Success) { Write-Host ('  at: ' + $place.Value) -ForegroundColor DarkGray }
}
Write-Host ''
if ($failed.Count) { Write-Host ('Failed {0} of {1}.' -f $failed.Count, $all.Count) -ForegroundColor Red; exit 1 }
if ($code -ne 0) { $log | ForEach-Object { Write-Host $_ }; Write-Host 'The run ended with an error.' -ForegroundColor Red; exit 3 }
Write-Host ('All tests passed: {0}.' -f $all.Count) -ForegroundColor Green
exit 0
