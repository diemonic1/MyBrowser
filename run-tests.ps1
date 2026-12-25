# Обычные тесты Windows-версии: логика программы без сети и без окон, на временных папках.
# Запуск:           powershell -ExecutionPolicy Bypass -File run-tests.ps1
# Только часть:     powershell -ExecutionPolicy Bypass -File run-tests.ps1 Bookmark      (по имени класса, см. UnitTests)
# Сам MyBrowser не запускается и не закрывается, данные пользователя не трогаются. Код выхода: 0 — всё прошло, 1 — есть упавшие, 3 — не собралось.
param([string]$Filter)

try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }
$project = Join-Path $PSScriptRoot 'UnitTests\MyBrowser.UnitTests.csproj'
Write-Host 'Собираю тесты...'
$build = dotnet build $project -c Release -v quiet -nologo 2>&1
if ($LASTEXITCODE -ne 0) {
    $build | ForEach-Object { Write-Host $_ }
    Write-Host 'Тесты не собрались: ошибка в коде, список выше.' -ForegroundColor Red
    exit 3
}

$results = Join-Path ([System.IO.Path]::GetTempPath()) ('MyBrowser.TestResults-' + [guid]::NewGuid().ToString('N'))
$arguments = @('test', $project, '-c', 'Release', '--no-build', '-nologo', '-v', 'quiet', '--logger', 'trx;LogFileName=r.trx', '--results-directory', $results,
    '--blame-hang-timeout', '2m', '--blame-hang-dump-type', 'none') # зациклившийся тест не держит прогон вечно
if ($Filter) { $arguments += @('--filter', "FullyQualifiedName~$Filter") }
$log = & dotnet @arguments 2>&1
$code = $LASTEXITCODE
$file = Join-Path $results 'r.trx'
if (-not (Test-Path $file)) {
    $log | ForEach-Object { Write-Host $_ }
    Write-Host 'Тесты не запустились или один из них завис (предел — 2 минуты): подробности выше.' -ForegroundColor Red
    exit 3
}
$trx = New-Object System.Xml.XmlDocument
$trx.Load($file)
Remove-Item $results -Recurse -Force -ErrorAction SilentlyContinue

$classes = @{}
foreach ($t in $trx.TestRun.TestDefinitions.UnitTest) { $classes[$t.id] = $t.TestMethod.className.Split('.')[-1] }
$all = @($trx.TestRun.Results.UnitTestResult)
if ($all.Count -eq 0 -or $null -eq $all[0]) {
    Write-Host "Нет тестов с именем «$Filter»." -ForegroundColor Red
    exit 3
}
$failed = @($all | Where-Object { $_.outcome -eq 'Failed' })
foreach ($g in $all | Group-Object { $classes[$_.testId] } | Sort-Object Name) {
    $bad = @($g.Group | Where-Object { $_.outcome -eq 'Failed' }).Count
    if ($bad) { Write-Host ('  УПАЛО {0,-20} {1} из {2}' -f $g.Name, $bad, $g.Count) -ForegroundColor Red }
    else { Write-Host ('  ОК    {0,-20} {1}' -f $g.Name, $g.Count) -ForegroundColor Green }
}
foreach ($f in $failed) {
    Write-Host ''
    Write-Host ('УПАЛО: {0} → {1}' -f $classes[$f.testId], $f.testName) -ForegroundColor Red
    Write-Host ($f.Output.ErrorInfo.Message)
    $place = [regex]::Match([string]$f.Output.ErrorInfo.StackTrace, '[^\\]+\.cs:line \d+')
    if ($place.Success) { Write-Host ('  место: ' + $place.Value) -ForegroundColor DarkGray }
}
Write-Host ''
if ($failed.Count) { Write-Host ('Упало {0} из {1}.' -f $failed.Count, $all.Count) -ForegroundColor Red; exit 1 }
if ($code -ne 0) { $log | ForEach-Object { Write-Host $_ }; Write-Host 'Прогон закончился с ошибкой.' -ForegroundColor Red; exit 3 }
Write-Host ('Все тесты прошли: {0}.' -f $all.Count) -ForegroundColor Green
exit 0
