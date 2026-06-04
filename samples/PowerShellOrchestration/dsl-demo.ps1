#!/usr/bin/env pwsh
# Demonstrates the Marcato PowerShell DSL: the same health-check workflow as Program.cs, but
# authored entirely in PowerShell instead of C#. Build the library first:
#   dotnet build src/Marcato.WorkflowNet.PowerShell
# then run:
#   pwsh samples/PowerShellOrchestration/dsl-demo.ps1

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module "$PSScriptRoot/../../src/Marcato.WorkflowNet.PowerShell/module/Marcato.Workflow.psd1" -Force

$sw = [System.Diagnostics.Stopwatch]::StartNew()

$result = Invoke-Workflow -Name 'ps-health-check' -MaxConcurrency 4 -InputData @{ datacenter = 'dc-east-1' } {
    Fork {
        Branch { Step cpu  { Start-Sleep -Milliseconds 800; @{ cpu  = 42; cpu_thread  = [System.Threading.Thread]::CurrentThread.ManagedThreadId } } }
        Branch { Step mem  { Start-Sleep -Milliseconds 800; @{ mem  = 71; mem_thread  = [System.Threading.Thread]::CurrentThread.ManagedThreadId } } }
        Branch { Step disk { Start-Sleep -Milliseconds 800; @{ disk = 88; disk_thread = [System.Threading.Thread]::CurrentThread.ManagedThreadId } } }
    }
    # -With supplies $config; $instanceId / $workflowVariables come from the context (read-only).
    Step assess -With @{ threshold = 80 } {
        $worst = [Math]::Max([Math]::Max($data['cpu'], $data['mem']), $data['disk'])
        $status = if ($worst -gt $config['threshold']) { 'alert' } else { 'ok' }
        @{ worst = $worst; status = $status; instance = $instanceId; datacenter = $workflowVariables['datacenter'] }
    }
    Decision triage {
        When { $data['status'] -eq 'alert' } {
            Step alert { @{ action = 'paged-oncall' } }
        }
        Otherwise {
            Step ok { @{ action = 'logged' } }
        }
    }
}

$sw.Stop()

Write-Host ''
Write-Host '─ result (PowerShell DSL) ───────────────────────────'
$result | Format-List cpu, mem, disk, worst, status, action, instance, datacenter
Write-Host "  cpu/mem/disk threads: $($result.cpu_thread), $($result.mem_thread), $($result.disk_thread)"
Write-Host "  elapsed $($sw.ElapsedMilliseconds) ms — three 800ms steps ran in parallel"
