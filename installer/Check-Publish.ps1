param([Parameter(Mandatory)][string]$Source)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Source).Path
# MSIX tooling is used for PRI generation even though the app is unpackaged.
Get-ChildItem -LiteralPath $root -Recurse -File -Filter '*.pri' | ForEach-Object {
    Write-Host "PRI $([IO.Path]::GetRelativePath($root, $_.FullName)) ($($_.Length) bytes)"
}
foreach ($name in @('RomForge.exe','RomForge.dll','RomForge.runtimeconfig.json','Microsoft.ui.xaml.dll')) {
    $file = Join-Path $root $name
    if (!(Test-Path -LiteralPath $file -PathType Leaf) -or (Get-Item -LiteralPath $file).Length -eq 0) {
        throw "Incomplete unpackaged WinUI publish: missing $name. Check EnableMsixTooling and resource generation."
    }
}
# Unpackaged WinUI may publish an assembly-named PRI instead of resources.pri.
# Preserve the generated name; do not rename, duplicate or replace runtime PRIs.
$appPri = @('RomForge.pri','resources.pri') | ForEach-Object {
    $candidate = Join-Path $root $_
    if ((Test-Path -LiteralPath $candidate -PathType Leaf) -and (Get-Item -LiteralPath $candidate).Length -gt 0) {
        Get-Item -LiteralPath $candidate
    }
}
if (!$appPri) { throw 'Incomplete WinUI publish: neither RomForge.pri nor resources.pri is present and nonempty.' }
foreach ($name in @('Microsoft.UI.pri','Microsoft.UI.Xaml.Controls.pri')) {
    $file = Join-Path $root $name
    if (!(Test-Path -LiteralPath $file -PathType Leaf) -or (Get-Item -LiteralPath $file).Length -eq 0) {
        throw "Incomplete WinUI publish: missing runtime resource $name"
    }
}
Write-Host "Application resource index: $(($appPri | ForEach-Object Name) -join ', ')"
$dll = Get-Item -LiteralPath (Join-Path $root 'Microsoft.ui.xaml.dll')
Write-Host "WinUI file version: $($dll.VersionInfo.FileVersion); product version: $($dll.VersionInfo.ProductVersion)"
$kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin'
if (Test-Path -LiteralPath $kits) {
    $makepri = Get-ChildItem -LiteralPath $kits -Directory | Where-Object { $_.Name -as [version] } |
        Sort-Object { [version]$_.Name } -Descending | ForEach-Object {
            $candidate = Join-Path $_.FullName 'x64/makepri.exe'
            if (Test-Path -LiteralPath $candidate) { $candidate }
        } | Select-Object -First 1
    if ($makepri) {
        foreach ($index in $appPri) {
        $dump = Join-Path ([IO.Path]::GetTempPath()) ("romforge-pri-" + [Guid]::NewGuid().ToString('N') + '.xml')
        try {
            & $makepri dump /if $index.FullName /of $dump /o
            if ($LASTEXITCODE -ne 0) { throw "Invalid resource index $($index.Name) (MakePri exit $LASTEXITCODE)" }
            [xml]$document = Get-Content -LiteralPath $dump -Raw
            $maps = $document.SelectNodes("//*[local-name()='ResourceMap']") | ForEach-Object { $_.GetAttribute('name') }
            Write-Host "PRI $($index.Name) maps: $($maps -join ', ')"
        } finally { Remove-Item -LiteralPath $dump -ErrorAction SilentlyContinue }
        }
    } else { Write-Host 'MakePri unavailable; file checks and GUI smoke still required.' }
}
