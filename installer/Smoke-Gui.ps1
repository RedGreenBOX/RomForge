param([Parameter(Mandatory)][string]$Source)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Source).Path
$exe = Join-Path $root 'RomForge.exe'
$oldSmoke = $env:ROMFORGE_SMOKE_TEST
$env:ROMFORGE_SMOKE_TEST = '1'
$p = $null
try {
    # Deliberately use a different current directory, as Explorer may do.
    $p = Start-Process -FilePath $exe -WorkingDirectory ([IO.Path]::GetTempPath()) -PassThru
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    $ready = $false
    while ([DateTime]::UtcNow -lt $deadline) {
        $p.Refresh()
        if ($p.HasExited) { throw "RomForge exited before showing its window: $($p.ExitCode)" }
        if ($p.MainWindowHandle -ne [IntPtr]::Zero -and $p.MainWindowTitle -eq 'RomForge' -and $p.Responding) {
            $ready = $true
            break
        }
        Start-Sleep -Milliseconds 250
    }
    if (!$ready) { throw 'RomForge did not show a responsive main window within 60 seconds' }
    Start-Sleep -Seconds 3
    $p.Refresh()
    if ($p.HasExited -or !$p.Responding -or $p.MainWindowHandle -eq [IntPtr]::Zero) {
        throw 'RomForge failed after initial window activation'
    }
    if (!$p.CloseMainWindow() -or !$p.WaitForExit(15000)) { throw 'RomForge failed to close normally' }
    if ($p.ExitCode -ne 0) { throw "RomForge exited with $($p.ExitCode)" }
    Write-Host 'GUI launch, responsive main window and normal shutdown passed.'
} finally {
    $env:ROMFORGE_SMOKE_TEST = $oldSmoke
    if ($null -ne $p) {
        if (!$p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
        foreach ($base in @($env:LOCALAPPDATA, [IO.Path]::GetTempPath())) {
            $log = Join-Path $base "RomForge/Logs/startup-$($p.Id).log"
            if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 100 }
        }
        $p.Dispose()
    }
}
