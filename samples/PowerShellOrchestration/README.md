# PowerShell Orchestration — `ScriptBlockActivity` spike

A spike exploring Marcato as a **PowerShell-native dataflow orchestrator**: workflow steps are
PowerShell scripts, and a `Fork` runs them as genuinely concurrent PowerShell — the
dependency-graph-with-joins that the language can't express natively (`ForEach-Object -Parallel` is
flat fan-out only; `Start-ThreadJob` makes you wire joins by hand; the old `workflow` keyword is
gone).

## What it proves

`dotnet run --project samples/PowerShellOrchestration` runs a health-check workflow:

```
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

## Spike findings / gotchas

- **Runspace affinity is the real constraint.** A scriptblock can't close over the caller's
  variables/functions/modules — they don't exist in the worker runspace. Inputs must arrive via
  `$data` (this is the same limitation `ForEach-Object -Parallel` has with `$using:`). Modules a
  script needs must be imported into the pool's session state.
- **Durability is off here** (in-memory event log, no snapshots) — this is the ephemeral
  orchestration use case. In-process runspaces let live .NET objects pass between steps with no
  serialization, which durability would forbid.
- **First-run overhead** — the elapsed time includes runspace-pool warmup + PowerShell JIT;
  steady-state runs are faster.

## Not yet built (next layers)

- The PowerShell **DSL / cmdlets** (`Invoke-Workflow { Step ...; Fork { Branch {...} } }`) so admins
  author from PowerShell instead of C#. This C# sample validates the underlying bridge first.
- `CancellationToken` / per-step timeout (the engine's `Execute` doesn't currently take one).
