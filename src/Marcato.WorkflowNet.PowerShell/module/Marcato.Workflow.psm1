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
        (Join-Path $PSScriptRoot "lib/$tfm"),                # packaged module (pack-module.ps1)
        (Join-Path $PSScriptRoot "..\bin\Debug\$tfm"),       # dev build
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
    <#
    .SYNOPSIS
        Builds and runs a Marcato workflow defined in PowerShell; returns the final token.
    .DESCRIPTION
        Evaluates the definition scriptblock (Step/Fork/Branch/Decision/When/Otherwise), builds the
        net, runs it to completion on an in-memory engine, and returns the final merged token as a
        PSCustomObject. Fork branches run concurrently on a runspace pool.
    .PARAMETER Definition
        The workflow body — a scriptblock of DSL keywords.
    .PARAMETER InputData
        Initial token data / instance variables (steps see these as $data and $workflowVariables).
    .PARAMETER MaxConcurrency
        Maximum parallel runspaces. Defaults to the processor count.
    .PARAMETER Name
        Workflow name, used for the net and step correlation.
    .EXAMPLE
        Invoke-Workflow { Fork { Branch { Step a { @{ x = 1 } } } Branch { Step b { @{ y = 2 } } } } }
    #>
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
    <#
    .SYNOPSIS
        Adds a workflow step whose body is a PowerShell script.
    .DESCRIPTION
        The script receives $data (token), $config (the -With block), $workflowVariables, $instanceId
        and $workflowName. Emit a hashtable to merge its entries onto the token.
    .PARAMETER Name
        Unique step name (becomes the transition id).
    .PARAMETER Script
        The step body.
    .PARAMETER With
        Static per-step configuration, surfaced to the script as $config.
    .PARAMETER Timeout
        Maximum run time for the step; the engine cancels it (PowerShell.Stop) and fails the step if
        it runs longer.
    .EXAMPLE
        Step deploy -With @{ target = 'web01' } -Timeout (New-TimeSpan -Seconds 30) {
            Restart-Service -Name $config['target']
        }
    #>
    param([Parameter(Mandatory, Position = 0)][string]$Name,
          [Parameter(Mandatory, Position = 1)][scriptblock]$Script,
          [hashtable]$With,
          [timespan]$Timeout)
    $sink = $global:MarcatoSinks.Peek()
    $config = $null
    if ($With) {
        $config = [System.Collections.Generic.Dictionary[string, object]]::new()
        foreach ($k in $With.Keys) { $config[$k] = $With[$k] }
    }
    $activity = [Marcato.WorkflowNet.PowerShell.ScriptBlockActivity]::new(
        $Name, $Script.ToString(), $global:MarcatoPool, $config)
    # Pass the timeout only when supplied (a bare [timespan] defaults to Zero).
    if ($PSBoundParameters.ContainsKey('Timeout')) {
        [void]$sink.Activity($activity, $Timeout)
    } else {
        [void]$sink.Activity($activity)
    }
}

function Fork {
    <#
    .SYNOPSIS
        Runs its Branch blocks in parallel (AND-split / join). Use inside a workflow definition.
    .EXAMPLE
        Fork { Branch { Step a { ... } } Branch { Step b { ... } } }
    #>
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
    <#
    .SYNOPSIS
        One parallel branch of a Fork. Use only inside a Fork block.
    #>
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
    <#
    .SYNOPSIS
        Conditional routing (XOR). Contains When blocks plus an optional Otherwise; first match wins.
    .EXAMPLE
        Decision route { When { $data['ok'] } { Step yes { ... } } Otherwise { Step no { ... } } }
    #>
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
    <#
    .SYNOPSIS
        A guarded branch of a Decision: run the body when the condition is true. Use inside Decision.
    .PARAMETER Condition
        A PowerShell condition over $data, e.g. { $data['status'] -eq 'alert' }.
    .PARAMETER Body
        Steps to run when the condition matches.
    #>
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
    <#
    .SYNOPSIS
        The fallback branch of a Decision, taken when no When matched. Use inside Decision.
    #>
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
