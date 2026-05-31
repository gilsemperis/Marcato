using System;
using System.Collections.Generic;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Marcato.WorkflowNet.Serialization;

/// <summary>
/// Loads a hand-editable YAML workflow definition into a runnable <see cref="WorkflowNet"/>.
///
/// Strategy (the key design decision): deserialize the YAML into the authoring tree
/// (<see cref="WorkflowDefinition"/>) and re-run <see cref="ActivityWorkflowBuilder"/> over it,
/// rather than reconstructing the expanded Petri net. The builder owns all the synthetic
/// place/transition wiring, so the file stays small and the net stays correct-by-construction.
///
/// Covers activities (automatic/manual/message/timed), decisions, repeat loops, parallel forks,
/// receive-or-timeout races, recovery points, and sub-workflows — all dispatched through
/// <see cref="EmitStep"/>. Sub-workflows require an engine and a child-workflow registry.
/// </summary>
public sealed class WorkflowDefinitionLoader
{
    private readonly ActivityRegistry _registry;
    private readonly GuardCompiler _guards;
    private readonly WorkflowEngine? _engine;
    private readonly IWorkflowRegistry? _childWorkflows;

    /// <param name="registry">Activity allow-list: maps definition activity names to types.</param>
    /// <param name="guards">Guard expression compiler (defaults to a fresh <see cref="GuardCompiler"/>).</param>
    /// <param name="engine">Engine sub-workflows run on. Required only if a definition uses <c>subWorkflow:</c>.</param>
    /// <param name="childWorkflows">Pre-built registry that resolves a <c>subWorkflow:</c> name to its
    /// child net. Required only if a definition uses <c>subWorkflow:</c>.</param>
    public WorkflowDefinitionLoader(
        ActivityRegistry registry,
        GuardCompiler? guards = null,
        WorkflowEngine? engine = null,
        IWorkflowRegistry? childWorkflows = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _guards = guards ?? new GuardCompiler();
        _engine = engine;
        _childWorkflows = childWorkflows;
    }

    private static readonly IDeserializer Yaml = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    /// <summary>Parse YAML into the authoring model without building a net.</summary>
    public WorkflowDefinition Parse(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
            throw new WorkflowDefinitionException("Workflow definition is empty.");
        try
        {
            return Yaml.Deserialize<WorkflowDefinition>(yaml)
                ?? throw new WorkflowDefinitionException("Workflow definition deserialized to null.");
        }
        catch (YamlException ex)
        {
            throw new WorkflowDefinitionException(
                $"Malformed workflow YAML at {ex.Start}: {ex.Message}", ex);
        }
    }

    /// <summary>Parse and build in one step.</summary>
    public WorkflowNet Load(string yaml) => Build(Parse(yaml));

    /// <summary>Build a <see cref="WorkflowNet"/> from an already-parsed definition.</summary>
    public WorkflowNet Build(WorkflowDefinition def)
    {
        ArgumentNullException.ThrowIfNull(def);
        if (string.IsNullOrWhiteSpace(def.Name))
            throw new WorkflowDefinitionException("Workflow 'name' is required.");

        var ctx = new BuildContext();
        var builder = new ActivityWorkflowBuilder(def.Name).WithStableTransitionIds();

        if (def.Steps.Count == 0)
            throw new WorkflowDefinitionException($"Workflow '{def.Name}' has no steps.");

        var rootSink = new RootSink(builder);
        foreach (var step in def.Steps)
            EmitStep(rootSink, step, ctx);

        var net = builder.Build();

        // Stable ids mean transition id == step name, so config registers by name post-build.
        foreach (var (name, config) in ctx.Configs)
            if (config.Count > 0)
                net.RegisterTransitionConfig(name, config);

        return net;
    }

    // Top-level steps build against the root ActivityWorkflowBuilder; nested steps (decision
    // branch bodies, repeat bodies) build against a BranchBuilder. Both expose the same construct
    // methods, so a small IStepSink abstraction lets one EmitStep handle every context — this is
    // where Fork / Receive / Recover / SubWorkflow recursion hangs as they are added.
    private void EmitStep(IStepSink sink, StepDefinition step, BuildContext ctx)
    {
        switch (Classify(step))
        {
            case StepKind.Activity:
                EmitActivity(sink, step, ctx);
                break;
            case StepKind.Decision:
                ctx.ClaimName(step.Decision!, "decision");
                sink.Decision(step.Decision!, d => EmitDecision(d, step, ctx));
                break;
            case StepKind.Repeat:
                ctx.ClaimName(step.Repeat!, "repeat");
                sink.Repeat(step.Repeat!, r => EmitRepeat(r, step, ctx));
                break;
            case StepKind.Fork:
                ctx.ClaimName(step.Fork!, "fork");
                sink.Fork(step.Fork!, f => EmitFork(f, step, ctx));
                break;
            case StepKind.Receive:
                ctx.ClaimName(step.Receive!, "receive");
                EmitReceive(sink, step, ctx);
                break;
            case StepKind.Recover:
                ctx.ClaimName(step.Recover!, "recover");
                if (step.Do.Count == 0)
                    throw new WorkflowDefinitionException(
                        $"Recover '{step.Recover}' must declare a non-empty 'do' body.");
                sink.RecoveryPoint(step.Recover!, bb => EmitBlock(bb, step.Do, ctx), step.MaxRetries);
                break;
            case StepKind.SubWorkflow:
                EmitSubWorkflow(sink, step, ctx);
                break;
        }
    }

    private void EmitActivity(IStepSink sink, StepDefinition step, BuildContext ctx)
    {
        if (string.IsNullOrWhiteSpace(step.Name))
            throw new WorkflowDefinitionException(
                $"Activity step '{step.Activity}' is missing a required unique 'name'.");

        ctx.ClaimName(step.Name, "activity");

        var activity = _registry.Create(step.Activity!);
        activity.Id = step.Name;                 // drives the deterministic transition id
        ctx.Configs.Add((step.Name, step.With));

        switch ((step.Kind ?? "automatic").ToLowerInvariant())
        {
            case "automatic":
                sink.Activity(activity);
                break;
            case "manual":
                sink.ManualActivity(activity, string.IsNullOrWhiteSpace(step.Role) ? "user" : step.Role!);
                break;
            case "message":
                sink.MessageActivity(activity,
                    Require(step.MessageType, step.Name, "messageType"),
                    Require(step.CorrelationKey, step.Name, "correlationKey"));
                break;
            case "timed":
                sink.TimedActivity(activity, DurationParser.Parse(step.Delay, $"Step '{step.Name}' delay"));
                break;
            default:
                throw new WorkflowDefinitionException(
                    $"Step '{step.Name}': unknown kind '{step.Kind}'. Expected automatic, manual, message, or timed.");
        }
    }

    private void EmitDecision(DecisionBuilder d, StepDefinition step, BuildContext ctx)
    {
        if (step.Branches.Count == 0)
            throw new WorkflowDefinitionException(
                $"Decision '{step.Decision}' must declare at least one branch under 'branches'.");

        foreach (var branch in step.Branches)
            d.Then(_guards.Compile(branch.When), bb => EmitBlock(bb, branch.Do, ctx));

        if (step.Else != null)
            d.Else(bb => EmitBlock(bb, step.Else.Do, ctx));
    }

    private void EmitRepeat(RepeatBuilder r, StepDefinition step, BuildContext ctx)
    {
        if (step.Do.Count == 0)
            throw new WorkflowDefinitionException(
                $"Repeat '{step.Repeat}' must declare a non-empty 'do' body.");

        r.While(_guards.Compile(step.While), bb => EmitBlock(bb, step.Do, ctx));
    }

    private void EmitFork(ForkBuilder f, StepDefinition step, BuildContext ctx)
    {
        if (step.Branches.Count == 0)
            throw new WorkflowDefinitionException(
                $"Fork '{step.Fork}' must declare at least one branch under 'branches'.");

        // Fork branches are unguarded — each is just a 'do:' body run in parallel.
        foreach (var branch in step.Branches)
            f.Branch(bb => EmitBlock(bb, branch.Do, ctx));
    }

    private void EmitReceive(IStepSink sink, StepDefinition step, BuildContext ctx)
    {
        var messageType   = Require(step.MessageType, step.Receive!, "messageType");
        var correlationKey = Require(step.CorrelationKey, step.Receive!, "correlationKey");
        var timeout = DurationParser.Parse(step.Timeout, $"Receive '{step.Receive}' timeout");
        var onReply = step.OnReply
            ?? throw new WorkflowDefinitionException($"Receive '{step.Receive}' requires an 'onReply' block.");
        var onTimeout = step.OnTimeout
            ?? throw new WorkflowDefinitionException($"Receive '{step.Receive}' requires an 'onTimeout' block.");

        sink.ReceiveOrTimeout(step.Receive!, messageType, correlationKey,
            bb => EmitBlock(bb, onReply.Do, ctx),
            timeout,
            bb => EmitBlock(bb, onTimeout.Do, ctx));
    }

    private void EmitSubWorkflow(IStepSink sink, StepDefinition step, BuildContext ctx)
    {
        if (string.IsNullOrWhiteSpace(step.Name))
            throw new WorkflowDefinitionException(
                $"Sub-workflow step '{step.SubWorkflow}' is missing a required unique 'name' (its transition id).");
        if (_engine == null || _childWorkflows == null)
            throw new WorkflowDefinitionException(
                $"Step '{step.Name}' uses 'subWorkflow' but the loader has no engine / child-workflow registry. " +
                "Pass 'engine' and 'childWorkflows' to the WorkflowDefinitionLoader constructor.");

        ctx.ClaimName(step.Name, "subWorkflow");
        var child = _childWorkflows.TryGet(step.SubWorkflow!)
            ?? throw new WorkflowDefinitionException(
                $"Step '{step.Name}': sub-workflow '{step.SubWorkflow}' is not registered in the child-workflow registry.");

        sink.SubWorkflow(step.Name, child, _engine);
    }

    // Emit a nested step sequence into a branch-scoped builder.
    private void EmitBlock(BranchBuilder bb, List<StepDefinition> steps, BuildContext ctx)
    {
        foreach (var child in steps)
            EmitStep(new BranchSink(bb), child, ctx);
    }

    private static string Require(string? value, string stepName, string field)
        => string.IsNullOrWhiteSpace(value)
            ? throw new WorkflowDefinitionException($"Step '{stepName}': '{field}' is required.")
            : value;

    private static StepKind Classify(StepDefinition step)
    {
        var keys = 0;
        if (!string.IsNullOrWhiteSpace(step.Activity)) keys++;
        if (!string.IsNullOrWhiteSpace(step.Decision)) keys++;
        if (!string.IsNullOrWhiteSpace(step.Repeat)) keys++;
        if (!string.IsNullOrWhiteSpace(step.Fork)) keys++;
        if (!string.IsNullOrWhiteSpace(step.Receive)) keys++;
        if (!string.IsNullOrWhiteSpace(step.Recover)) keys++;
        if (!string.IsNullOrWhiteSpace(step.SubWorkflow)) keys++;

        if (keys > 1)
            throw new WorkflowDefinitionException(
                $"Step '{step.Name ?? step.Decision ?? step.Repeat ?? step.Fork ?? step.Receive ?? step.Recover ?? step.SubWorkflow}' " +
                "sets more than one type discriminator; a step has exactly one type.");

        if (!string.IsNullOrWhiteSpace(step.Activity)) return StepKind.Activity;
        if (!string.IsNullOrWhiteSpace(step.Decision)) return StepKind.Decision;
        if (!string.IsNullOrWhiteSpace(step.Repeat)) return StepKind.Repeat;
        if (!string.IsNullOrWhiteSpace(step.Fork)) return StepKind.Fork;
        if (!string.IsNullOrWhiteSpace(step.Receive)) return StepKind.Receive;
        if (!string.IsNullOrWhiteSpace(step.Recover)) return StepKind.Recover;
        if (!string.IsNullOrWhiteSpace(step.SubWorkflow)) return StepKind.SubWorkflow;

        throw new WorkflowDefinitionException(
            "Step has no recognized type key. Expected one of: " +
            "'activity', 'decision', 'repeat', 'fork', 'receive', 'recover', 'subWorkflow'.");
    }

    private enum StepKind { Activity, Decision, Repeat, Fork, Receive, Recover, SubWorkflow }

    // ── Step sinks ───────────────────────────────────────────────────────────────────────────
    // ActivityWorkflowBuilder (top level) and BranchBuilder (nested bodies) expose the same
    // construct methods but share no base type; these thin adapters let EmitStep target either.
    private interface IStepSink
    {
        void Activity(Activity activity);
        void ManualActivity(Activity activity, string role);
        void MessageActivity(Activity activity, string messageType, string correlationKey);
        void TimedActivity(Activity activity, TimeSpan delay);
        void Decision(string id, Action<DecisionBuilder> configure);
        void Repeat(string id, Action<RepeatBuilder> configure);
        void Fork(string id, Action<ForkBuilder> configure);
        void ReceiveOrTimeout(string id, string messageType, string correlationKey,
            Action<BranchBuilder> onReply, TimeSpan timeout, Action<BranchBuilder> onTimeout);
        void RecoveryPoint(string scopeId, Action<BranchBuilder> configure, int maxRetries);
        void SubWorkflow(string id, WorkflowNet child, WorkflowEngine engine);
    }

    private sealed class RootSink(ActivityWorkflowBuilder b) : IStepSink
    {
        public void Activity(Activity a) => b.Activity(a);
        public void ManualActivity(Activity a, string role) => b.ManualActivity(a, role);
        public void MessageActivity(Activity a, string t, string k) => b.MessageActivity(a, t, k);
        public void TimedActivity(Activity a, TimeSpan delay) => b.TimedActivity(a, delay);
        public void Decision(string id, Action<DecisionBuilder> c) => b.Decision(id, c);
        public void Repeat(string id, Action<RepeatBuilder> c) => b.Repeat(id, c);
        public void Fork(string id, Action<ForkBuilder> c) => b.Fork(id, c);
        public void ReceiveOrTimeout(string id, string t, string k,
            Action<BranchBuilder> r, TimeSpan to, Action<BranchBuilder> ot) => b.ReceiveOrTimeout(id, t, k, r, to, ot);
        public void RecoveryPoint(string scopeId, Action<BranchBuilder> c, int maxRetries) => b.RecoveryPoint(scopeId, c, maxRetries);
        public void SubWorkflow(string id, WorkflowNet child, WorkflowEngine engine) => b.SubWorkflow(id, child, engine);
    }

    private sealed class BranchSink(BranchBuilder b) : IStepSink
    {
        public void Activity(Activity a) => b.Activity(a);
        public void ManualActivity(Activity a, string role) => b.ManualActivity(a, role);
        public void MessageActivity(Activity a, string t, string k) => b.MessageActivity(a, t, k);
        public void TimedActivity(Activity a, TimeSpan delay) => b.TimedActivity(a, delay);
        public void Decision(string id, Action<DecisionBuilder> c) => b.Decision(id, c);
        public void Repeat(string id, Action<RepeatBuilder> c) => b.Repeat(id, c);
        public void Fork(string id, Action<ForkBuilder> c) => b.Fork(id, c);
        public void ReceiveOrTimeout(string id, string t, string k,
            Action<BranchBuilder> r, TimeSpan to, Action<BranchBuilder> ot) => b.ReceiveOrTimeout(id, t, k, r, to, ot);
        public void RecoveryPoint(string scopeId, Action<BranchBuilder> c, int maxRetries) => b.RecoveryPoint(scopeId, c, maxRetries);
        public void SubWorkflow(string id, WorkflowNet child, WorkflowEngine engine) => b.SubWorkflow(id, child, engine);
    }

    // Accumulates cross-step state during a build: the global unique-name set (#1) and the
    // per-step config to register on the net after it is built.
    private sealed class BuildContext
    {
        private readonly HashSet<string> _names = new(StringComparer.Ordinal);
        public List<(string Name, IReadOnlyDictionary<string, object> Config)> Configs { get; } = new();

        public void ClaimName(string name, string role)
        {
            if (!_names.Add(name))
                throw new WorkflowDefinitionException(
                    $"Duplicate name '{name}' ({role}). Names must be unique across the whole definition.");
        }
    }
}
