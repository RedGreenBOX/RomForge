param(
    [Parameter(Mandatory)][ValidateSet('x64','arm64')][string]$Architecture,
    [Parameter(Mandatory)][string]$Source,
    [Parameter(Mandatory)][string]$Output,
    [Parameter(Mandatory)][string]$Version
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path -LiteralPath $Source).Path
if (!(Test-Path -LiteralPath (Join-Path $root 'RomForge.exe') -PathType Leaf)) { throw 'Missing published GUI' }
New-Item -ItemType Directory -Path $Output -Force | Out-Null
$out = (Resolve-Path -LiteralPath $Output).Path
$iscc = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'
if (!(Test-Path -LiteralPath $iscc -PathType Leaf)) {
    $command = Get-Command ISCC.exe -ErrorAction Stop
    $iscc = $command.Source
}
# Refuse to mistake an older installer for a successful new compilation.
$package = Join-Path $out "RomForge-Setup-$Architecture.exe"
if (Test-Path -LiteralPath $package) { Remove-Item -LiteralPath $package -Force }
$timer = [Diagnostics.Stopwatch]::StartNew()
& $iscc "/DAppSource=$root" "/DTargetArch=$Architecture" "/DAppVersion=$Version" "/O$out" (Join-Path $PSScriptRoot 'RomForge.iss')
$package = Join-Path $out "RomForge-Setup-$Architecture.exe"
if (!(Test-Path -LiteralPath $package -PathType Leaf) -or (Get-Item -LiteralPath $package).Length -lt 1MB) {
    throw "Missing or incomplete installer: $package"
}

$timer.Stop()
Write-Host ("Installer {0}: {1:N0} bytes, compilation {2:N1} seconds" -f $Architecture,(Get-Item -LiteralPath $package).Length,$timer.Elapsed.TotalSeconds)
