# Checks whether the external services the program depends on are alive: translation, suggestions, image search, weather, extensions and others.
# Run:  powershell -ExecutionPolicy Bypass -File check-services.ps1
# MyBrowser itself is not started or closed, user data is not touched. Exit code: 0 = everything works, 1 = there are failures, 2 = something could not be checked.
$project = Join-Path $PSScriptRoot 'tests\Services\MyBrowser.Tests.csproj'
$build = dotnet build $project -c Release -v quiet -nologo 2>&1
if ($LASTEXITCODE -ne 0) {
    $build | Write-Host
    Write-Host 'The check did not build: this is an error in the code, not in the services.' -ForegroundColor Red
    exit 3
}
dotnet run --project $project -c Release --no-build
exit $LASTEXITCODE
