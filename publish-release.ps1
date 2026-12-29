#requires -Version 7.0
<#
.SYNOPSIS
    Publishes the Windows version built by release.ps1 in GitHub releases.
.DESCRIPTION
    Packs publish\ (what was checked) into an archive; the version is taken from src/MyBrowser.csproj, the tag is windows-vX.Y.Z.
    The release is created as a draft and becomes visible only after the file is uploaded and checked.
    The GitHub sign-in is the one `git push` uses; another token can be given in the GH_TOKEN variable. Details: docs/RELEASE.md.
.PARAMETER Notes
    What changed, it is shown in the update window. One line is published as is, several lines separated by commas become a list.
.PARAMETER NotesFile
    A file with the description (UTF-8, Markdown), instead of -Notes.
.PARAMETER DryRun
    Only check everything and show what would be published.
.EXAMPLE
    ./publish-release.ps1 -Notes "Faster start", "Fixed the downloads list"
#>
[CmdletBinding()]
param(
    [string[]]$Notes,
    [string]$NotesFile,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$repo = 'diemonic1/MyBrowser'
$tagPrefix = 'windows-v' # the program looks for its own releases by it
$api = "https://api.github.com/repos/$repo"
$root = $PSScriptRoot

function Invoke-Git {
    $out = & git -C $root @args
    if ($LASTEXITCODE -ne 0) { throw "Command failed: git $args" }
    return $out
}

function Get-Token {
    if ($env:GH_TOKEN) { return $env:GH_TOKEN }
    $answer = "protocol=https`nhost=github.com`n`n" | & git -C $root credential fill
    foreach ($line in $answer) {
        if ($line.StartsWith('password=')) { return $line.Substring(9) }
    }
    throw 'Not signed in to GitHub. Run git push once or set a token in the GH_TOKEN variable.'
}

function Invoke-GitHub([string]$Method, [string]$Url, $Body) {
    $request = @{ Method = $Method; Uri = $Url; Headers = $headers }
    if ($Body) {
        $request.Body = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json $Body))
        $request.ContentType = 'application/json; charset=utf-8'
    }
    return Invoke-RestMethod @request
}

# --- What changed ---
if ($Notes -and $NotesFile) { throw 'Give one of the two: -Notes or -NotesFile.' }
if ($NotesFile) {
    $text = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $NotesFile).ProviderPath)
}
else {
    if (-not $Notes -and -not [Console]::IsInputRedirected) {
        Write-Host 'What changed? One item per line, an empty line ends the list.'
        $Notes = @(while ($line = Read-Host '-') { $line })
    }
    if ($Notes.Count -gt 1) { $text = ($Notes | ForEach-Object { "- $_" }) -join "`n" }
    else { $text = "$Notes" }
}
$text = $text.Trim()
if (-not $text) { throw 'There is no description of the changes. Give it in -Notes or -NotesFile.' }

# --- The build that release.ps1 left in publish ---
$project = [IO.File]::ReadAllText("$root/src/MyBrowser.csproj")
if ($project -notmatch '<Version>(\d+\.\d+\.\d+)</Version>') { throw 'MyBrowser.csproj has no <Version>X.Y.Z</Version>.' }
$version = $Matches[1]
$tag = "$tagPrefix$version"
$title = "MyBrowser for Windows $version"
$publish = Join-Path $root 'publish'
foreach ($name in 'MyBrowser.exe', 'app/MyBrowser.dll') {
    $built = Join-Path $publish $name
    if (-not (Test-Path -LiteralPath $built)) { throw "There is no publish/$name. Run release.ps1 first." }
    $builtVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($built).FileVersion
    if ($builtVersion -ne "$version.0") { throw "publish/$name is version $builtVersion, and MyBrowser.csproj has $version. Run release.ps1 again." }
}

# --- Git: what is published must be in origin/main ---
if (Invoke-Git status --porcelain) { throw 'There are uncommitted changes. Commit and push them first.' }
Invoke-Git fetch --quiet origin main
$commit = Invoke-Git log -1 --format=%H '-G<Version>' -- src/MyBrowser.csproj
& git -C $root merge-base --is-ancestor $commit origin/main
if ($LASTEXITCODE -ne 0) { throw "The commit with version $version is not in origin/main yet. Push it first." }
if (Invoke-Git diff --name-only $commit HEAD -- . ':!docs' ':!*.md' ':!*.ps1' ':!tests' ':!tools') {
    throw "The code changed after $version was built. Run release.ps1, commit and push."
}

# --- GitHub ---
$headers = @{
    Authorization          = "Bearer $(Get-Token)"
    Accept                 = 'application/vnd.github+json'
    'X-GitHub-Api-Version' = '2022-11-28'
    'User-Agent'           = 'MyBrowser'
}
$info = Invoke-GitHub GET $api
if (-not $info.permissions.push) { throw "This GitHub account may not publish in $repo." }
if ($info.private) {
    $closed = "$repo is private: the program checks for updates without signing in and will not see the release. Make the repository public first."
    if ($DryRun) { Write-Warning $closed } else { throw $closed }
}
if (@(Invoke-GitHub GET "$api/git/matching-refs/tags/$tag") | Where-Object { $_.ref -eq "refs/tags/$tag" }) { throw "The tag $tag is already on GitHub. Build a new version." }
$newest = @(Invoke-GitHub GET "$api/releases?per_page=50") | ForEach-Object { $_ } |
    Where-Object { -not $_.draft -and "$($_.tag_name)" -match "^$tagPrefix(\d+\.\d+\.\d+)$" } |
    ForEach-Object { [Version]$_.tag_name.Substring($tagPrefix.Length) } | Sort-Object | Select-Object -Last 1
if ($newest -and $newest -ge [Version]$version) { throw "The release $newest is not older than $version. The program would not see such an update." }

# --- The archive: one folder MyBrowser with the exe and app ---
$fileName = "MyBrowser_windows_v$version.zip"
$folder = Join-Path $root 'src/obj/release'
if (Test-Path -LiteralPath $folder) { Remove-Item -LiteralPath $folder -Recurse -Force }
$null = New-Item -ItemType Directory -Force "$folder/MyBrowser"
Copy-Item -LiteralPath "$publish/MyBrowser.exe", "$publish/app" -Destination "$folder/MyBrowser" -Recurse
$file = Join-Path $folder $fileName
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory("$folder/MyBrowser", $file, [IO.Compression.CompressionLevel]::Optimal, $true)

$hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
Write-Host "Release:  $title, tag $tag ($repo)"
Write-Host "File:     $fileName, $([Math]::Round((Get-Item -LiteralPath $file).Length / 1MB, 1)) MB"
Write-Host "Commit:   $(Invoke-Git log -1 '--format=%h %s' $commit)"
Write-Host "Changes:`n$text`n"
if ($DryRun) {
    Write-Host 'Everything is in order, nothing was published.'
    return
}

$release = Invoke-GitHub POST "$api/releases" @{
    tag_name         = $tag
    target_commitish = "$commit"
    name             = $title
    body             = $text
    draft            = $true
}
try {
    Write-Host 'Uploading...'
    $uploadUrl = $release.upload_url -replace '\{.*$', ''
    $asset = Invoke-RestMethod -Method POST -Uri "${uploadUrl}?name=$fileName" -Headers $headers -InFile $file -ContentType 'application/zip'
    if ($asset.digest -and $asset.digest -ne "sha256:$hash") { throw 'The upload is damaged: the checksum does not match.' }
    $published = Invoke-GitHub PATCH $release.url @{ draft = $false; make_latest = 'true' }
}
catch {
    # It may have been published even if the answer did not arrive. A published release is not deleted.
    $state = try { Invoke-GitHub GET $release.url } catch { $null }
    if ($state -and $state.draft) {
        Invoke-GitHub DELETE $release.url | Out-Null
        Write-Warning 'The release was not published, the draft is deleted.'
    }
    else {
        Write-Warning "Check the release by hand: https://github.com/$repo/releases"
    }
    throw
}

Write-Host "Published: $($published.html_url)"
