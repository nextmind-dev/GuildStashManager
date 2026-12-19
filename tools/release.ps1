<#
  Builds a release of Guild Stash Manager.

  Usage:  powershell -File tools\release.ps1            (version is taken from GuildStash.App.csproj)

  Output (in .\release\):
    GuildStash.exe            single self-contained program (no .NET to install)
    GuildStash.exe.sha256     checksum the in-app updater verifies before installing
    GuildStash-v<ver>-win-x64.zip   the exe + README + LICENSE, for first-time users

  Publishing is a manual step on purpose: create a GitHub release tagged v<ver> in the repository named in
  src\GuildStash.Core\Update.cs (AppInfo.UpdateRepo) and attach GuildStash.exe and GuildStash.exe.sha256.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $root 'src\GuildStash.App\GuildStash.App.csproj'
$version = ([xml](Get-Content $proj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$out = Join-Path $root 'release'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }

& dotnet test (Join-Path $root 'tests\GuildStash.Tests') --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Tests failed - release aborted.' }

& dotnet publish $proj -c Release -o $out --nologo
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
Get-ChildItem $out -Exclude 'GuildStash.exe' | Remove-Item -Force -Recurse      # drop stray symbol files

$exe = Join-Path $out 'GuildStash.exe'
$hash = (Get-FileHash $exe -Algorithm SHA256).Hash.ToLower()
"$hash  GuildStash.exe" | Set-Content (Join-Path $out 'GuildStash.exe.sha256') -Encoding ascii

$stage = Join-Path $out 'zip'; New-Item $stage -ItemType Directory | Out-Null
Copy-Item $exe $stage; Copy-Item (Join-Path $root 'README.md'), (Join-Path $root 'LICENSE') $stage
Compress-Archive -Path "$stage\*" -DestinationPath (Join-Path $out "GuildStash-v$version-win-x64.zip")
Remove-Item $stage -Recurse -Force

"Version : $version"
"SHA-256 : $hash"
Get-ChildItem $out | Select-Object Name, @{n='MB';e={[math]::Round($_.Length/1MB,1)}}
