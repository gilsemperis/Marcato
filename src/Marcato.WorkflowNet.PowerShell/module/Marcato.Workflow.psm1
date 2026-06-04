# Marcato PowerShell DSL — author and run a workflow whose steps are PowerShell scriptblocks.
#
#   Invoke-Workflow {
#       Step diagnose {
#           Fork {
#               Branch { Step cpu  { @{ cpu  = 42 } } }
#               Branch { Step disk { @{ disk = 88 } } }
#           }
#       }
#       Step assess { @{ status = (if ($data['disk'] -gt 80) {'alert'} else {'ok'}) } }
#       Decision triage {
#           When { $data['status'] -eq 'alert' } { Step page { Write-Information 'paging' } }
#           Otherwise { Step ok { } }
#       }
#   } -InputData @{ ... }
#
# The DSL drives Marcato's ActivityWorkflowBuilder via a stack of "sinks"; each Step becomes a
# ScriptBlockActivity, each When guard a PowerShellGuard. Fork branches run concurrently on a
# runspace pool. Returns the final merged token as a PSCustomObject.

# --- Load the Marcato assemblies (dev: project bin; packaged: ./lib) ---
function Import-MarcatoAssemblies {
    # Already loaded? (robust across -Force re-imports)
    if ('Marcato.WorkflowNet.PowerShell.ScriptRunspacePool' -as [type]) { return }

    # Load the build matching this pwsh's runtime (PowerShell 7.5 = net9.0, etc.).
    $tfm = "net$([System.Environment]::Version.Major).0"
    $candidates = @(
        (Join-Path $PSScriptRoot 'lib'),
        (Join-Path $PSScriptRoot "..\bin\Debug\$tfm"),
        (Join-Path $PSScriptRoot "..\bin\Release\$tfm")
    )
    $dir = $candidates | Where-Object { Test-Path (Join-Path $_ 'Marcato.WorkflowNet.PowerShell.dll') } | Select-Object -First 1
    if (-not $dir) {
        throw "Marcato assemblies not found. Build src/Marcato.WorkflowNet.PowerShell first. Searched: $($candidates -join '; ')"
    }
    $global:MarcatoBinDir = (Resolve-Path $dir).Path

    # The default load context probes pwsh's directory, not ours, so transitive deps (e.g.
    # Microsoft.Extensions.Logging.Abstractions) aren't found. Resolve any missing assembly from
    # our bin folder. Only fires when default resolution fails, so it never shadows pwsh's own.
    $handler = [System.Func[System.Runtime.Loader.AssemblyLoadContext, System.Reflection.AssemblyName, System.Reflection.Assembly]] {
        param($ctx, $asmName)
        $p = Join-Path $global:MarcatoBinDir "$($asmName.Name).dll"
        if (Test-Path $p) { return $ctx.LoadFromAssemblyPath($p) }
        return $null
    }
    [System.Runtime.Loader.AssemblyLoadContext]::Default.add_Resolving($handler)

    # Add-Type -Path registers the assemblies with PowerShell's type resolver (LoadFrom does not).
    foreach ($name in 'Marcato.PetriNet', 'Marcato.WorkflowNet', 'Marcato.WorkflowNet.PowerShell') {
        Add-Type -Path (Join-Path $global:MarcatoBinDir "$name.dll")
    }
}
Import-MarcatoAssemblies

# The DSL keyword functions and the user's scriptblocks run in different session states, and
# .GetNewClosure() rebinds $script:. A global stack of "current sinks" is the one scope every
# function and closure sees reliably. One workflow is built at a time (single-threaded), so this
# is safe; Invoke-Workflow clears it in finally.

function Invoke-Workflow {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory, Position = 0)][scriptblock]$Definition,
        [hashtable]$InputData,
        [int]$MaxConcurrency = 0,
        [string]$Name = 'ps-workflow'
    )

    $pool = [Marcato.WorkflowNet.PowerShell.ScriptRunspacePool]::new($MaxConcurrency)
    $global:MarcatoPool = $pool
    $global:MarcatoSinks = [System.Collections.Generic.Stack[object]]::new()
    try {
        $builder = [Marcato.WorkflowNet.ActivityWorkflowBuilder]::new($Name)
        $global:MarcatoSinks.Push($builder)
        & $Definition
        [void]$global:MarcatoSinks.Pop()

        $net = $builder.Build()

        $log = [Marcato.WorkflowNet.InMemoryWorkflowEventLog]::new()
        $engine = [Marcato.WorkflowNet.WorkflowEngine]::new($null, $log, $null, $null, $null, $null, $null)

        $id = [Guid]::NewGuid().ToString('N').Substring(0, 12)
        $dict = $null
        if ($InputData) {
            $dict = [System.Collections.Generic.Dictionary[string, object]]::new()
            foreach ($k in $InputData.Keys) { $dict[$k] = $InputData[$k] }
        }
        $instance = $engine.CreateInstance($net, $id, $dict)
        [void]$engine.ExecuteToCompletion($instance, 1000).GetAwaiter().GetResult()

        $events = $log.ReadInstanceAsync($id).GetAwaiter().GetResult()
        $completed = @($events | Where-Object { $_ -is [Marcato.WorkflowNet.TransitionCompletedEvent] })
        $final = $completed[-1].OutputData
        $obj = [ordered]@{}
        foreach ($k in $final.Keys) { $obj[$k] = $final[$k] }
        [pscustomobject]$obj
    }
    finally {
        $pool.Dispose()
        Remove-Variable -Name MarcatoPool, MarcatoSinks -Scope Global -ErrorAction SilentlyContinue
    }
}

function Step {
    param([Parameter(Mandatory, Position = 0)][string]$Name,
          [Parameter(Mandatory, Position = 1)][scriptblock]$Script,
          [hashtable]$With)
    $sink = $global:MarcatoSinks.Peek()
    $config = $null
    if ($With) {
        $config = [System.Collections.Generic.Dictionary[string, object]]::new()
        foreach ($k in $With.Keys) { $config[$k] = $With[$k] }
    }
    $activity = [Marcato.WorkflowNet.PowerShell.ScriptBlockActivity]::new(
        $Name, $Script.ToString(), $global:MarcatoPool, $config)
    [void]$sink.Activity($activity)
}

function Fork {
    param([Parameter(Mandatory, Position = 0)][scriptblock]$Body)
    $sink = $global:MarcatoSinks.Peek()
    [Action[Marcato.WorkflowNet.ForkBuilder]]$action = {
        param($fb)
        $global:MarcatoSinks.Push($fb)
        try { & $Body } finally { [void]$global:MarcatoSinks.Pop() }
    }.GetNewClosure()
    [void]$sink.Fork($action)
}

function Branch {
    param([Parameter(Mandatory, Position = 0)][scriptblock]$Body)
    $fb = $global:MarcatoSinks.Peek()
    [Action[Marcato.WorkflowNet.BranchBuilder]]$action = {
        param($bb)
        $global:MarcatoSinks.Push($bb)
        try { & $Body } finally { [void]$global:MarcatoSinks.Pop() }
    }.GetNewClosure()
    [void]$fb.Branch($action)
}

function Decision {
    param([Parameter(Mandatory, Position = 0)][string]$Name,
          [Parameter(Mandatory, Position = 1)][scriptblock]$Body)
    $sink = $global:MarcatoSinks.Peek()
    [Action[Marcato.WorkflowNet.DecisionBuilder]]$action = {
        param($db)
        $global:MarcatoSinks.Push($db)
        try { & $Body } finally { [void]$global:MarcatoSinks.Pop() }
    }.GetNewClosure()
    [void]$sink.Decision($Name, $action)
}

function When {
    param([Parameter(Mandatory, Position = 0)][scriptblock]$Condition,
          [Parameter(Mandatory, Position = 1)][scriptblock]$Body)
    $db = $global:MarcatoSinks.Peek()
    $guard = [Marcato.WorkflowNet.PowerShell.PowerShellGuard]::Compile($Condition.ToString(), $global:MarcatoPool)
    [Action[Marcato.WorkflowNet.BranchBuilder]]$action = {
        param($bb)
        $global:MarcatoSinks.Push($bb)
        try { & $Body } finally { [void]$global:MarcatoSinks.Pop() }
    }.GetNewClosure()
    [void]$db.Then($guard, $action)
}

function Otherwise {
    param([Parameter(Mandatory, Position = 0)][scriptblock]$Body)
    $db = $global:MarcatoSinks.Peek()
    [Action[Marcato.WorkflowNet.BranchBuilder]]$action = {
        param($bb)
        $global:MarcatoSinks.Push($bb)
        try { & $Body } finally { [void]$global:MarcatoSinks.Pop() }
    }.GetNewClosure()
    [void]$db.Else($action)
}

Export-ModuleMember -Function Invoke-Workflow, Step, Fork, Branch, Decision, When, Otherwise
