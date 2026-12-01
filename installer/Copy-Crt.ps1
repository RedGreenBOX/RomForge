param(
    [Parameter(Mandatory)][ValidateSet('x64','arm64')][string]$Architecture,
    [Parameter(Mandatory)][string]$Source
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Source).Path
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
if (!(Test-Path -LiteralPath $vswhere)) { throw 'Visual Studio locator not found' }
$installations = & $vswhere -all -products '*' -prerelease -property installationPath
if ($LASTEXITCODE -ne 0) { throw 'vswhere failed' }
$crt = foreach ($installation in $installations) {
    $redist = Join-Path $installation 'VC/Redist/MSVC'
    if (Test-Path -LiteralPath $redist) {
        foreach ($version in Get-ChildItem -LiteralPath $redist -Directory) {
            $parsed = $version.Name -as [version]
            if ($null -eq $parsed) { continue }
            $archPath = Join-Path $version.FullName $Architecture
            if (Test-Path -LiteralPath $archPath) {
                foreach ($folder in Get-ChildItem -LiteralPath $archPath -Directory -Filter 'Microsoft.VC*.CRT') {
                    if ((Test-Path (Join-Path $folder.FullName 'vcruntime140.dll')) -and (Test-Path (Join-Path $folder.FullName 'msvcp140.dll'))) {
                        [pscustomobject]@{Version=$parsed; Path=$folder.FullName}
                    }
                }
            }
        }
    }
}
$selected = $crt | Sort-Object Version -Descending | Select-Object -First 1
if ($null -eq $selected) { throw "Redistributable C++ CRT for $Architecture not found" }
foreach ($dll in Get-ChildItem -LiteralPath $selected.Path -File -Filter '*.dll') {
    $target = Join-Path $root $dll.Name
    if (!(Test-Path -LiteralPath $target) -or [version]$dll.VersionInfo.FileVersionRaw -gt [version](Get-Item -LiteralPath $target).VersionInfo.FileVersionRaw) {
        Copy-Item -LiteralPath $dll.FullName -Destination $target -Force
    }
}
Write-Host "Bundled app-local C++ runtime $($selected.Version) for $Architecture"
