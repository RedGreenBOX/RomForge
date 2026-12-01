param(
    [Parameter(Mandatory)][string]$Source,
    [Parameter(Mandatory)][string]$Symbols,
    [Parameter(Mandatory)][string]$Report
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Source).Path
$symbolRoot = [IO.Path]::GetFullPath($Symbols)
$reportPath = [IO.Path]::GetFullPath($Report)
$prefix = $root.TrimEnd('\','/') + [IO.Path]::DirectorySeparatorChar
if ($symbolRoot.Equals($root,[StringComparison]::OrdinalIgnoreCase) -or
    $symbolRoot.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase) -or
    $reportPath.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) {
    throw 'Symbols and packaging report must be outside the application payload'
}
$files = @(Get-ChildItem -LiteralPath $root -File -Recurse)
$before = [long](($files | Measure-Object -Property Length -Sum).Sum)
$symbolsMoved = 0
$symbolBytes = [long]0
# Keep all managed/native DLLs, resources, licenses, and other runtime files.
# Only debugger symbols are separated, not removed from the CI build.
foreach ($file in $files | Where-Object Extension -eq '.pdb') {
    $relative = [IO.Path]::GetRelativePath($root,$file.FullName)
    $target = Join-Path $symbolRoot $relative
    New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($target)) -Force | Out-Null
    if (Test-Path -LiteralPath $target) { throw "Symbol output already exists: $relative" }
    $symbolBytes += $file.Length
    Move-Item -LiteralPath $file.FullName -Destination $target
    $symbolsMoved++
}
$remaining = @(Get-ChildItem -LiteralPath $root -File -Recurse)
$after = [long](($remaining | Measure-Object -Property Length -Sum).Sum)
if ($before - $after -ne $symbolBytes -or $remaining.Count -ne $files.Count - $symbolsMoved) {
    throw 'Unexpected publication payload change'
}
$statistics = [ordered]@{
    schemaVersion = 1
    commit = $env:GITHUB_SHA
    filesBefore = $files.Count
    filesAfter = $remaining.Count
    payloadBytesBefore = $before
    payloadBytesAfter = $after
    symbolsSeparated = $symbolsMoved
    symbolBytesSeparated = $symbolBytes
    largestFiles = @($remaining | Sort-Object Length -Descending | Select-Object -First 20 | ForEach-Object {
        [ordered]@{ path = [IO.Path]::GetRelativePath($root,$_.FullName).Replace('\','/'); bytes = $_.Length }
    })
}
New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($reportPath)) -Force | Out-Null
$statistics | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $reportPath -Encoding utf8
Write-Host "Payload: $before -> $after bytes; $symbolsMoved symbol files separated ($symbolBytes bytes)."
