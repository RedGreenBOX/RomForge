param(
    [Parameter(Mandatory)][string]$Installer,
    [Parameter(Mandatory)][string]$Source
)
$ErrorActionPreference = 'Stop'
$installerPath = (Resolve-Path -LiteralPath $Installer).Path
$sourcePath = (Resolve-Path -LiteralPath $Source).Path
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ("romforge-installer-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testRoot | Out-Null
$destination = Join-Path $testRoot 'app'
$installLog = Join-Path $testRoot 'install.log'
$uninstallLog = Join-Path $testRoot 'uninstall.log'
try {
    $installTimer = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process -FilePath $installerPath -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/SP-',"/DIR=""$destination""","/LOG=""$installLog""") -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "Installer exited with $($p.ExitCode)" }
    $installTimer.Stop()
    Write-Host ("Installation completed in {0:N2} seconds" -f $installTimer.Elapsed.TotalSeconds)
    foreach ($file in Get-ChildItem -LiteralPath $sourcePath -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($sourcePath, $file.FullName)
        $installed = Join-Path $destination $relative
        if (!(Test-Path -LiteralPath $installed -PathType Leaf)) { throw "Missing installed file: $relative" }
        if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath $installed).Hash) {
            throw "Installed file hash mismatch: $relative"
        }
    }
    & (Join-Path $PSScriptRoot 'Smoke-Gui.ps1') -Source $destination
    $uninstaller = Join-Path $destination 'unins000.exe'
    if (!(Test-Path -LiteralPath $uninstaller)) { throw 'Missing uninstaller' }
    $p = Start-Process -FilePath $uninstaller -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',"/LOG=""$uninstallLog""") -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "Uninstaller exited with $($p.ExitCode)" }
    if (Test-Path -LiteralPath (Join-Path $destination 'RomForge.exe')) { throw 'Application remains after uninstall' }
    $remaining = @(Get-ChildItem -LiteralPath $sourcePath -File -Recurse | Where-Object {
        Test-Path -LiteralPath (Join-Path $destination ([IO.Path]::GetRelativePath($sourcePath,$_.FullName)))
    })
    if ($remaining.Count -ne 0) { throw "Uninstall left $($remaining.Count) packaged files" }
    Write-Host 'Installer payload verification and uninstall passed.'
} finally {
    foreach ($log in @($installLog,$uninstallLog)) {
        if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 35 }
    }
    if (Test-Path -LiteralPath $testRoot) { Remove-Item -LiteralPath $testRoot -Recurse -Force }
}
