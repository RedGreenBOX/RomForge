param(
    [Parameter(Mandatory)][ValidateSet('win-x64','win-arm64')][string]$Rid,
    [Parameter(Mandatory)][string]$Output,
    [Parameter(Mandatory)][string]$Symbols,
    [Parameter(Mandatory)][string]$Report
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$project = Join-Path (Split-Path -Parent $PSScriptRoot) 'src/RomForge.App/RomForge.App.csproj'
$architecture = $Rid.Substring(4)
$platform = if ($architecture -eq 'x64') { 'x64' } else { 'ARM64' }
$root = [IO.Path]::GetFullPath($Output)
if (Test-Path -LiteralPath $root) { throw 'Choose a new GUI publish directory; stale binaries are not allowed.' }
$timer = [Diagnostics.Stopwatch]::StartNew()
dotnet publish $project -c Release -r $Rid "-p:Platform=$platform" --self-contained true -o $root
if ($LASTEXITCODE -ne 0) { throw "Publish failed for $Rid" }
$publishSeconds = $timer.Elapsed.TotalSeconds
& (Join-Path $PSScriptRoot 'Check-Publish.ps1') -Source $root
& (Join-Path $PSScriptRoot 'Copy-Crt.ps1') -Architecture $architecture -Source $root
& (Join-Path $PSScriptRoot 'Prepare-Publish.ps1') -Source $root -Symbols $Symbols -Report $Report
if ($architecture -eq 'x64') { & (Join-Path $PSScriptRoot 'Smoke-Gui.ps1') -Source $root }
Get-ChildItem -LiteralPath $root -File -Recurse | Sort-Object FullName | ForEach-Object {
    $relative = [IO.Path]::GetRelativePath($root, $_.FullName).Replace('\', '/')
    "$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $relative"
} | Set-Content -LiteralPath (Join-Path $root 'SHA256SUMS.txt') -Encoding utf8
$stats = Get-Content -LiteralPath $Report -Raw | ConvertFrom-Json -AsHashtable
$stats.publishSeconds = [Math]::Round($publishSeconds,2)
$stats.architecture = $architecture
$stats.manifestBytes = (Get-Item -LiteralPath (Join-Path $root 'SHA256SUMS.txt')).Length
$stats | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $Report -Encoding utf8
