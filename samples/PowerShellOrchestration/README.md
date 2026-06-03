# PowerShell Orchestration — `ScriptBlockActivity` spike

A spike exploring Marcato as a **PowerShell-native dataflow orchestrator**: workflow steps are
PowerShell scripts, and a `Fork` runs them as genuinely concurrent PowerShell — the
dependency-graph-with-joins that the language can't express natively (`ForEach-Object -Parallel` is
flat fan-out only; `Start-ThreadJob` makes you wire joins by hand; the old `workflow` keyword is
gone).

## What it proves

`dotnet run --project samples/PowerShellOrchestration` runs a health-check workflow:

```text
Fork ─┬─ cpu   (Start-Sleep 800ms; emit @{ cpu  = 42 })
      ├─ mem   (Start-Sleep 800ms; emit @{ mem  = 71 })   → and-join → assess → Decision ─┬─ alert
      └─ disk  (Start-Sleep 800ms; emit @{ disk = 88 })                                   └─ ok
```

Sample output shows the three scripts ran on **different threads at the same millisecond**, and the
whole thing finishes in ~one 800ms sleep, not three — concurrency confirmed. The branch outputs
merge into one token, `assess` computes a verdict, and the decision routes on it.

## The pieces (`Marcato.WorkflowNet.PowerShell`)

- **`ScriptRunspacePool`** — a `RunspacePool` (full default session state). Runspaces aren't
  thread-safe, so concurrent fork branches each borrow their own; that's what makes the fork
  parallel.
- **`ScriptBlockActivity`** — runs a script on a borrowed runspace. Data contract:
  - token data is injected as `$data` (read `$data['key']`);
  - emit a hashtable to merge onto the token (use disjoint keys across parallel branches — the
    engine joins last-write-wins);
  - Warning/Verbose/Information → the activity logger; the error stream (or a thrown error) fails
    the step.

## The PowerShell DSL

`Program.cs` drives the bridge from C#. The same workflow can be authored entirely in PowerShell via
the `Marcato.Workflow` module ([src/Marcato.WorkflowNet.PowerShell/module](../../src/Marcato.WorkflowNet.PowerShell/module)):

```powershell
Import-Module src/Marcato.WorkflowNet.PowerShell/module/Marcato.Workflow.psd1
Invoke-Workflow -MaxConcurrency 4 {
    Fork {
        Branch { Step cpu  { Start-Sleep -Milliseconds 800; @{ cpu  = 42 } } }
        Branch { Step disk { Start-Sleep -Milliseconds 800; @{ disk = 88 } } }
    }
    Step assess {
        $worst  = [Math]::Max($data['cpu'], $data['disk'])
        $status = if ($worst -gt 80) { 'alert' } else { 'ok' }
        @{ worst = $worst; status = $status }
    }
    Decision triage {
        When { $data['status'] -eq 'alert' } { Step page { @{ action = 'paged-oncall' } } }
        Otherwise { Step ok { @{ action = 'logged' } } }
    }
}
```

`Step`/`Fork`/`Branch`/`Decision`/`When`/`Otherwise` drive the fluent builder via a stack of "sinks";
each `Step` is a `ScriptBlockActivity`, each `When` a `PowerShellGuard`. The result is the final
merged token as a `PSCustomObject`. Run [dsl-demo.ps1](dsl-demo.ps1) to see it.

## Spike findings / gotchas

- **The PS-facing assemblies must target the runtime pwsh runs on.** PowerShell 7.5 runs on .NET 9,
  so the chain (`Marcato.PetriNet`, `Marcato.WorkflowNet`, `Marcato.WorkflowNet.PowerShell`)
  multi-targets `net9.0;net10.0`; the module loads the build matching the host (`net9.0` here). A
  net10-only build cannot load into today's pwsh.
- **Dependency loading.** Loading into an existing pwsh, the default load context probes pwsh's
  directory, not ours — so transitive deps (e.g. `Microsoft.Extensions.Logging.Abstractions`, which
  pwsh 7.5 doesn't ship) need an `AssemblyLoadContext.Resolving` handler pointed at our bin, plus
  `CopyLocalLockFileAssemblies` so the dep is actually in our output.
- **Runspace affinity is the real constraint.** A scriptblock can't close over the caller's
  variables/functions/modules — they don't exist in the worker runspace. Inputs must arrive via
  `$data` (the same limitation `ForEach-Object -Parallel` has with `$using:`); modules a script
  needs must be imported into the pool's session state.
- **`Otherwise`, not `Else`** — `else` is a PowerShell keyword and can't be a command name.
- **Avoid an inline `(if …)` inside a hashtable literal** in a step body — it mis-renders through
  `ScriptBlock.ToString()`. Compute on a preceding line (`$x = if (…) {…} else {…}`) and emit `$x`.
- **Durability is off** (in-memory event log, no snapshots) — the ephemeral orchestration use case.
  In-process runspaces let live .NET objects pass between steps with no serialization, which
  durability would forbid. First-run timing also includes runspace-pool warmup + PowerShell JIT.

## Not yet built (next layers)

- `CancellationToken` / per-step timeout (the engine's `Execute` doesn't currently take one).
- Packaging the module with a bundled `lib/` so it imports without a dev build present.
