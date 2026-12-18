[CmdletBinding()]
param(
    [string]$Version,
    [switch]$Zip,
    [switch]$Deploy,
    [string]$OutputRoot
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = Join-Path $PSScriptRoot 'bin/Release'
}
$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'mod/meitou.json') -Raw | ConvertFrom-Json
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = $manifest.version
}
if ($Version -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') {
    throw 'Use a three-part version such as 0.2.0.'
}

$project = Join-Path $PSScriptRoot 'TAMA.csproj'
$projectXml = [xml](Get-Content -LiteralPath $project -Raw)
$reference = $projectXml.SelectSingleNode('//PackageReference[@Include="Meitou.References"]').Version
if ($manifest.gameVersion -notmatch '^>=(\d+\.\d+\.\d+)(?: <=(\d+\.\d+\.\d+))?$' -or $reference -ne "[$($Matches[1])]") {
    throw "The manifest minimum ($($manifest.gameVersion)) must match the pinned Meitou.References version ($reference)."
}
if ($Matches[2] -and [version]$Matches[2] -lt [version]$Matches[1]) {
    throw "The manifest maximum must not be lower than its minimum ($($manifest.gameVersion))."
}
$release = Join-Path $OutputRoot $Version
$mod = Join-Path $release 'TAMA'
dotnet build $project --configuration Release --output $mod --nologo "-p:Version=$Version"
if ($LASTEXITCODE -ne 0) {
    throw "The Release build failed with exit code $LASTEXITCODE."
}

# Older builds reused this version folder and copied the authoring skeleton into it.
$obsoleteSkeleton = Join-Path $mod 'Bolter/tama-fixed-rifle-female.skeleton'
if (Test-Path -LiteralPath $obsoleteSkeleton) { Remove-Item -LiteralPath $obsoleteSkeleton }
$manifest.version = $Version
[IO.File]::WriteAllText((Join-Path $mod 'meitou.json'), ($manifest | ConvertTo-Json -Depth 8),
    [Text.UTF8Encoding]::new($false))
Write-Host "Mod folder: $mod"

if ($Deploy) {
    $destination = 'D:\SteamRIP\Kenshi\mods\TAMA'
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    $assets = Get-ChildItem -LiteralPath $mod |
        Where-Object { $_.Name -notin 'TAMA.dll', 'TAMA.pdb', 'TAMA.deps.json' }
    foreach ($asset in $assets) {
        Copy-Item -LiteralPath $asset.FullName -Destination $destination -Recurse -Force
    }
    $dll = Join-Path $mod 'TAMA.dll'
    $installedDll = Join-Path $destination 'TAMA.dll'
    Copy-Item -LiteralPath $dll -Destination $installedDll -Force
    if ((Get-FileHash -LiteralPath $dll).Hash -ne (Get-FileHash -LiteralPath $installedDll).Hash) {
        throw 'The deployed DLL does not match the local build.'
    }
    Write-Host "Deployed to: $destination"
}

if ($Zip) {
    $archive = Join-Path $release "TAMA-$Version.zip"
    Compress-Archive -LiteralPath $mod -DestinationPath $archive -CompressionLevel Optimal -Force
    Write-Host "ZIP: $archive"
}
