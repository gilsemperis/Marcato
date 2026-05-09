#!/usr/bin/env pwsh
#Requires -Version 7
<#
.SYNOPSIS
    Packs VibeWorkflow libraries to a local NuGet feed and runs package-based smoke tests.
.DESCRIPTION
    1. Runs the standard test suite (project references)
    2. Packs both libraries to ./nuget-local
    3. Restores and runs the smoke test project, which uses PackageReference
       instead of ProjectReference — verifying the packages are consumable.
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Root      = $PSScriptRoot
$LocalFeed = Join-Path $Root "nuget-local"
$SmokeProj = Join-Path $Root "tests/VibeWorkflow.PackageSmoke/VibeWorkflow.PackageSmoke.csproj"

function Step($msg) { Write-Host "`n==> $msg" -ForegroundColor Cyan }
function Ok($msg)   { Write-Host "    $msg" -ForegroundColor Green }

# ── 1. Standard tests (project references) ──────────────────────────────────
Step "Running standard test suite (project references)"
dotnet test $Root --configuration Release --no-build 2>&1 | Tee-Object -Variable testOut
if ($LASTEXITCODE -ne 0) {
    dotnet test $Root --configuration Release
    if ($LASTEXITCODE -ne 0) { Write-Error "Standard tests failed"; exit 1 }
}
Ok "Standard tests passed"

# ── 2. Pack ─────────────────────────────────────────────────────────────────
Step "Packing libraries to local feed: $LocalFeed"

if (Test-Path $LocalFeed) { Remove-Item -Recurse -Force $LocalFeed }
New-Item -ItemType Directory -Path $LocalFeed | Out-Null

dotnet pack "$Root/src/VibeWorkflow.PetriNet" --configuration Release --output $LocalFeed
if ($LASTEXITCODE -ne 0) { Write-Error "Pack failed for VibeWorkflow.PetriNet"; exit 1 }

dotnet pack "$Root/src/VibeWorkflow.WorkflowNet" --configuration Release --output $LocalFeed
if ($LASTEXITCODE -ne 0) { Write-Error "Pack failed for VibeWorkflow.WorkflowNet"; exit 1 }

$packages = Get-ChildItem $LocalFeed -Filter "*.nupkg" | Select-Object -ExpandProperty Name
Ok "Packages created:"
$packages | ForEach-Object { Ok "  $_" }

# ── 3. Clear cached versions so restore picks up the fresh local packages ───
Step "Clearing NuGet global cache for VibeWorkflow.*"
$cacheRoot = dotnet nuget locals global-packages --list |
    Select-String 'global-packages: (.+)' |
    ForEach-Object { $_.Matches[0].Groups[1].Value.Trim() }

@("vibeworkflow.petri*", "vibeworkflow.workflow*") | ForEach-Object {
    $path = Join-Path $cacheRoot $_
    if (Test-Path $path) { Remove-Item -Recurse -Force $path }
}
Ok "Cache cleared"

# ── 4. Smoke tests (package references) ─────────────────────────────────────
Step "Running smoke tests against local NuGet packages"
dotnet restore $SmokeProj --force
dotnet build   $SmokeProj --configuration Release --no-restore
dotnet test    $SmokeProj --configuration Release --no-build
if ($LASTEXITCODE -ne 0) { Write-Error "Smoke tests failed"; exit 1 }
Ok "Smoke tests passed — packages are well-formed and consumable"

Write-Host "`nAll done." -ForegroundColor Green
