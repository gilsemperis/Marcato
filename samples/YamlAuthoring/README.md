# YAML Authoring — Marcato Sample

The sample that shows the **serialization path**: a workflow defined in a hand-editable YAML file
and loaded at runtime through an `ActivityRegistry` + `WorkflowDefinitionLoader`. Every other
sample builds its net with the fluent C# builder; this one builds it from
[`ticket-triage.yaml`](ticket-triage.yaml) and never names a workflow shape in code.

## What it demonstrates

1. **The `ActivityRegistry` is a name → type allow-list.** The loader instantiates *only* names the
   host registered — a serialized definition (untrusted input) can never name an arbitrary type.
   ```csharp
   var registry = new ActivityRegistry()
       .Register<LogActivity>()       // keyed under the class name "LogActivity"
       .Register<AssignActivity>()
       .Register<NotifyActivity>();

   var workflow = new WorkflowDefinitionLoader(registry).Load(yaml);
   ```
   For an activity with host-injected dependencies you register a factory instead:
   `registry.Register("Foo", () => new FooActivity(service))`.

2. **`with:` config drives behavior.** The three activities are *generic* — none hard-codes a
   message, queue, or channel. Each reads its `with:` block, surfaced by the engine as
   `IActivityContext.Config`. The same `AssignActivity` type is reused at three steps with three
   different queues, purely from the file.

3. **The allow-list is a security boundary.** The sample also tries to load a definition naming an
   unregistered `DeleteAllTheThingsActivity` and shows the loader rejecting it.

## Running it

```bash
dotnet run --project samples/YamlAuthoring
```

The triage workflow routes three tickets by `priority` + `tier` (supplied as instance data):

| Ticket | priority / tier | Queue |
| --- | --- | --- |
| TICK-001 | high / gold | premium |
| TICK-002 | high / standard | priority |
| TICK-003 | low / standard | standard |

**Edit [`ticket-triage.yaml`](ticket-triage.yaml)** — change a queue, add a branch, reorder steps —
and re-run. The behavior changes with no recompile. (The YAML is copied next to the executable, so
edit the copy in `bin/` for a quick experiment, or the source and rebuild.)

## Decision routing: first-match-wins

A `decision` is **first-match-wins**: the token goes to the first branch whose `when:` guard is true
(in declaration order), and to `else:` if none match — just like `if / else if / else`. You don't
have to prove the guards are globally disjoint; ordering resolves any overlap.

As a safety net, if more than one guard *is* true at runtime the engine still takes only the first
but logs a `not mutually exclusive` warning, so an unintended overlap surfaces instead of hiding.
This file keeps its guards disjoint anyway (`priority == "high" && tier != "gold"`), so no warning
fires.
