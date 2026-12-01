param([Parameter(Mandatory)][string]$Source)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Source).Path
# MSIX tooling is used for PRI generation even though the app is unpackaged.
Get-ChildItem -LiteralPath $root -Recurse -File -Filter '*.pri' | ForEach-Object {
    Write-Host "PRI $([IO.Path]::GetRelativePath($root, $_.FullName)) ($($_.Length) bytes)"
}
foreach ($name in @('RomForge.exe','RomForge.dll','RomForge.runtimeconfig.json','Microsoft.ui.xaml.dll','resources.pri')) {
    $file = Join-Path $root $name
    if (!(Test-Path -LiteralPath $file -PathType Leaf) -or (Get-Item -LiteralPath $file).Length -eq 0) {
        throw "Incomplete unpackaged WinUI publish: missing $name. Check EnableMsixTooling and resource generation."
    }
}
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
        $dump = Join-Path ([IO.Path]::GetTempPath()) ("romforge-pri-" + [Guid]::NewGuid().ToString('N') + '.xml')
        try {
            & $makepri dump /if (Join-Path $root 'resources.pri') /of $dump /o
            if ($LASTEXITCODE -ne 0) { throw "Invalid resource index (MakePri exit $LASTEXITCODE)" }
            [xml]$document = Get-Content -LiteralPath $dump -Raw
            $maps = $document.SelectNodes("//*[local-name()='ResourceMap']") | ForEach-Object { $_.GetAttribute('name') }
            Write-Host "Root PRI maps: $($maps -join ', ')"
        } finally { Remove-Item -LiteralPath $dump -ErrorAction SilentlyContinue }
    }
}
