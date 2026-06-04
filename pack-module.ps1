#!/usr/bin/env pwsh
#Requires -Version 7
<#
.SYNOPSIS
    Stages the Marcato.Workflow PowerShell module as a self-contained, installable folder.
.DESCRIPTION
    Builds Marcato.WorkflowNet.PowerShell for net9.0 and net10.0, then assembles
    artifacts/Marcato.Workflow/ with the module files and a per-runtime lib/<tfm>/ holding only the
    assemblies pwsh does not already provide. The module's loader probes lib/<tfm> first, so the
    result imports without a dev build present:

        Import-Module ./artifacts/Marcato.Workflow/Marcato.Workflow.psd1
#>
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Root      = $PSScriptRoot
$Proj      = Join-Path $Root 'src/Marcato.WorkflowNet.PowerShell/Marcato.WorkflowNet.PowerShell.csproj'
$ModuleSrc = Join-Path $Root 'src/Marcato.WorkflowNet.PowerShell/module'
$Stage     = Join-Path $Root 'artifacts/Marcato.Workflow'
$Config    = 'Release'
$Tfms      = @('net9.0', 'net10.0')

function Step($m) { Write-Host "`n==> $m" -ForegroundColor Cyan }

Step "Building $Config for: $($Tfms -join ', ')"
foreach ($tfm in $Tfms) {
    dotnet build $Proj -c $Config -f $tfm --nologo -v q
    if ($LASTEXITCODE -ne 0) { Write-Error "Build failed for $tfm"; exit 1 }
}

Step "Staging module at $Stage"
if (Test-Path $Stage) { Remove-Item -Recurse -Force $Stage }
New-Item -ItemType Directory -Path $Stage | Out-Null

Copy-Item (Join-Path $ModuleSrc 'Marcato.Workflow.psd1') $Stage
Copy-Item (Join-Path $ModuleSrc 'Marcato.Workflow.psm1') $Stage

foreach ($tfm in $Tfms) {
    $libDir = Join-Path $Stage "lib/$tfm"
    New-Item -ItemType Directory -Path $libDir | Out-Null
    # The build output is already curated (only the assemblies pwsh lacks), so copy it wholesale.
    $binDir = Join-Path $Root "src/Marcato.WorkflowNet.PowerShell/bin/$Config/$tfm"
    Copy-Item (Join-Path $binDir '*.dll') $libDir
    $names = (Get-ChildItem $libDir -Filter *.dll | Select-Object -ExpandProperty Name) -join ', '
    Write-Host "    lib/$tfm : $names"
}

Write-Host "`nModule staged. Import with:" -ForegroundColor Green
Write-Host "    Import-Module $Stage/Marcato.Workflow.psd1"
