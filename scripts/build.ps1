[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repoRoot 'src\FreeTeamsDeck\FreeTeamsDeck.csproj'
$plugin = Join-Path $repoRoot 'plugin\com.manankakkar.free-teams-controls.sdPlugin'
$pluginBin = Join-Path $plugin 'bin'
$artifacts = Join-Path $repoRoot 'artifacts'

if (Test-Path -LiteralPath $pluginBin) {
    Remove-Item -LiteralPath $pluginBin -Recurse -Force
}

New-Item -ItemType Directory -Path $pluginBin -Force | Out-Null
New-Item -ItemType Directory -Path $artifacts -Force | Out-Null

dotnet publish $project `
    --configuration Release `
    --framework net8.0-windows `
    --runtime win-x64 `
    --self-contained true `
    --output $pluginBin `
    -p:PublishSingleFile=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None

if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

npx --yes @elgato/cli@1.8.1 validate $plugin
if ($LASTEXITCODE -ne 0) { throw 'Stream Deck validation failed.' }

npx --yes @elgato/cli@1.8.1 pack $plugin --output $artifacts --force --no-update-check
if ($LASTEXITCODE -ne 0) { throw 'Stream Deck packaging failed.' }

Write-Host "Installer created in $artifacts"
