param(
    [Parameter(Mandatory)][ValidateSet('x64','arm64')][string]$Architecture,
    [Parameter(Mandatory)][string]$Source,
    [Parameter(Mandatory)][string]$Output,
    [Parameter(Mandatory)][string]$Version,
    [ValidateSet('auto','baseline','sorted')][string]$CompressionProfile = 'auto',
    [string]$Report
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = (Resolve-Path -LiteralPath $Source).Path
if (!(Test-Path -LiteralPath (Join-Path $root 'RomForge.exe') -PathType Leaf)) { throw 'Missing published GUI' }
New-Item -ItemType Directory -Path $Output -Force | Out-Null
$out = (Resolve-Path -LiteralPath $Output).Path
$prefix = $root.TrimEnd('\','/') + [IO.Path]::DirectorySeparatorChar
if ($out.Equals($root,[StringComparison]::OrdinalIgnoreCase) -or $out.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) {
    throw 'Installer output must be outside the application payload'
}
$reportPath = if ($Report) { [IO.Path]::GetFullPath($Report) } else { $null }
if ($reportPath -and ($reportPath.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase) -or $reportPath.Equals($root,[StringComparison]::OrdinalIgnoreCase))) {
    throw 'Installer report must be outside the application payload'
}
$iscc = Join-Path ([Environment]::GetEnvironmentVariable('ProgramFiles(x86)')) 'Inno Setup 6\ISCC.exe'
if (!(Test-Path -LiteralPath $iscc -PathType Leaf)) {
    $command = Get-Command ISCC.exe -ErrorAction Stop
    $iscc = $command.Source
}
$name = "RomForge-Setup-$Architecture.exe"
$package = Join-Path $out $name
if ($reportPath -and $reportPath.Equals($package,[StringComparison]::OrdinalIgnoreCase)) { throw 'Report would overwrite installer' }
$stage = Join-Path $out ('.romforge-pack-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage | Out-Null
try {
    $profiles = if ($CompressionProfile -eq 'auto') { @('baseline','sorted') } else { @($CompressionProfile) }
    $results = @()
    foreach ($profile in $profiles) {
        $candidateDir = Join-Path $stage $profile
        New-Item -ItemType Directory -Path $candidateDir | Out-Null
        $candidate = Join-Path $candidateDir $name
        $order = if ($profile -eq 'sorted') { 1 } else { 0 }
        $timer = [Diagnostics.Stopwatch]::StartNew()
        & $iscc "/DAppSource=$root" "/DTargetArch=$Architecture" "/DAppVersion=$Version" "/DCompactOrder=$order" "/O$candidateDir" (Join-Path $PSScriptRoot 'RomForge.iss')
        $exitCode = $LASTEXITCODE
        $timer.Stop()
        if ($exitCode -ne 0 -or !(Test-Path -LiteralPath $candidate -PathType Leaf) -or (Get-Item -LiteralPath $candidate).Length -lt 1MB) {
            throw "Installer compilation failed for $profile (exit $exitCode)"
        }
        $size = (Get-Item -LiteralPath $candidate).Length
        $results += [pscustomobject]@{ profile = $profile; bytes = [long]$size; seconds = [Math]::Round($timer.Elapsed.TotalSeconds,2); path = $candidate }
        Write-Host ("Installer {0}/{1}: {2:N0} bytes, compilation {3:N1} seconds" -f $Architecture,$profile,$size,$timer.Elapsed.TotalSeconds)
    }
    $winner = $results | Sort-Object bytes,@{Expression={if ($_.profile -eq 'baseline') { 0 } else { 1 }}} | Select-Object -First 1
    $baseline = $results | Where-Object profile -eq 'baseline' | Select-Object -First 1
    $stats = [ordered]@{
        schemaVersion = 1
        architecture = $Architecture
        version = $Version
        selectedProfile = $winner.profile
        installerBytes = $winner.bytes
        savedBytes = if ($baseline) { $baseline.bytes - $winner.bytes } else { $null }
        candidates = @($results | Select-Object profile,bytes,seconds)
    }
    if ($reportPath) {
        New-Item -ItemType Directory -Force -Path ([IO.Path]::GetDirectoryName($reportPath)) | Out-Null
        $stats | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $reportPath -Encoding utf8
    }
    [IO.File]::Move($winner.path,$package,$true)
    Write-Host "Selected $($winner.profile): $($winner.bytes) bytes"
}
finally { Remove-Item -LiteralPath $stage -Recurse -Force }
