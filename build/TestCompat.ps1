$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Push-Location $root
try {
    & "$PSScriptRoot/Build.ps1" -Version 1.7
    $sdk = if ($env:DOTNET_EXE) { $env:DOTNET_EXE } else { 'dotnet' }
    & $sdk build scripts/CompatRegression -c Release -p:RimWorldVersion=1.7 -p:NuGetAudit=false
    if ($LASTEXITCODE -ne 0) { throw 'Compatibility regression build failed.' }
    foreach ($mode in @('legacy', 'ref-backend', 'preview-drift', 'dormant-raids')) {
        & $sdk run --no-build --project scripts/CompatRegression -c Release -p:RimWorldVersion=1.7 -- $mode
        if ($LASTEXITCODE -ne 0) { throw "Compatibility regression failed: $mode" }
    }
    $insectoids = Join-Path $root '../_references/VanillaFactionsExpanded-Insectoids2/1.7/Assemblies/VFEInsectoids.dll'
    if (Test-Path -LiteralPath $insectoids) {
        & $sdk run --no-build --project scripts/CompatRegression -c Release -p:RimWorldVersion=1.7 -- insectoids $insectoids
        if ($LASTEXITCODE -ne 0) { throw 'Insectoids 2 placement regression failed.' }
    }
} finally { Pop-Location }
