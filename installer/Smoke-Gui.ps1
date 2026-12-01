param([Parameter(Mandatory)][string]$Source)
$ErrorActionPreference = 'Stop'
if (-not ('RomForgeSmokeNative' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class RomForgeSmokeNative {
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", SetLastError=true)] public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wparam, IntPtr lparam);
}
'@
}
$root = (Resolve-Path -LiteralPath $Source).Path
$exe = Join-Path $root 'RomForge.exe'
$oldSmoke = $env:ROMFORGE_SMOKE_TEST
$env:ROMFORGE_SMOKE_TEST = '1'
$p = $null
$started = Get-Date
$logs = @()
function Read-SmokeLog {
    foreach ($log in $logs) {
        if (Test-Path -LiteralPath $log) {
            $lines = Get-Content -LiteralPath $log -Raw -ErrorAction SilentlyContinue
            if ($lines) { $lines }
        }
    }
}
try {
    $p = Start-Process -FilePath $exe -WorkingDirectory ([IO.Path]::GetTempPath()) -PassThru
    $logs = @($env:LOCALAPPDATA, [IO.Path]::GetTempPath()) | Where-Object { $_ } | ForEach-Object {
        Join-Path $_ "RomForge/Logs/startup-$($p.Id).log"
    }
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    $hwnd = [IntPtr]::Zero
    $ready = $false
    while ([DateTime]::UtcNow -lt $deadline) {
        $p.Refresh()
        if ($p.HasExited) { throw "RomForge exited before completing UI initialization: $($p.ExitCode)" }
        $logText = (Read-SmokeLog) -join "\n"
        if ($logText -match 'SMOKE HWND=(\d+)') { $hwnd = [IntPtr]([long]$Matches[1]) }
        if ($hwnd -ne [IntPtr]::Zero -and $logText -match 'SMOKE UI ready' -and [RomForgeSmokeNative]::IsWindow($hwnd) -and [RomForgeSmokeNative]::IsWindowVisible($hwnd)) {
            [uint32]$ownerPid = 0
            [void][RomForgeSmokeNative]::GetWindowThreadProcessId($hwnd, [ref]$ownerPid)
            if ($ownerPid -ne $p.Id) { throw "Main HWND belongs to another process: $ownerPid" }
            $ready = $true
            break
        }
        Start-Sleep -Milliseconds 250
    }
    if (!$ready) { throw "RomForge did not render a visible window and complete twelve UI dispatcher heartbeats within 60 seconds (HWND=$hwnd)" }
    # Close the exact WinUI HWND rather than an arbitrary window chosen by Process.MainWindowHandle.
    if (![RomForgeSmokeNative]::PostMessage($hwnd, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)) { throw 'Failed to send WM_CLOSE to the WinUI window' }
    if (!$p.WaitForExit(15000)) { throw 'RomForge failed to close normally' }
    if ($p.ExitCode -ne 0) { throw "RomForge exited with $($p.ExitCode)" }
    if (((Read-SmokeLog) -join "\n") -notmatch 'SMOKE window closed') { throw 'Missing normal window close event' }
    Write-Host 'GUI launch, visible loaded window, UI heartbeat and normal shutdown passed.'
} catch {
    if ($null -ne $p) {
        $p.Refresh()
        Write-Host "Process $($p.Id): exited=$($p.HasExited)"
        if ($p.HasExited) { Write-Host "Exit code: $($p.ExitCode)" }
    }
    try {
        Get-WinEvent -FilterHashtable @{LogName='Application'; StartTime=$started; Id=1000,1001,1026} -ErrorAction SilentlyContinue |
            Where-Object { $_.Message -match 'RomForge' } | Select-Object -First 10 TimeCreated,Id,ProviderName,Message | Format-List | Out-Host
    } catch { Write-Host "Windows event diagnostics unavailable: $_" }
    throw
} finally {
    $env:ROMFORGE_SMOKE_TEST = $oldSmoke
    if ($null -ne $p) {
        if (!$p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
        foreach ($log in $logs) {
            if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 100 }
        }
        $p.Dispose()
    }
}
