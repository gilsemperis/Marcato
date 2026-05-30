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
/// Covers activities (automatic/manual/message/timed), decisions, and repeat loops. Fork /
/// Recover / Receive / SubWorkflow plug in at the same dispatch point (<see cref="EmitStep"/>).
/// </summary>
public sealed class WorkflowDefinitionLoader
{
    private readonly ActivityRegistry _registry;
    private readonly GuardCompiler _guards;

    public WorkflowDefinitionLoader(ActivityRegistry registry, GuardCompiler? guards = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _guards = guards ?? new GuardCompiler();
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
        {
            var guard = _guards.Compile(branch.When);
            d.Then(guard, bb =>
            {
                foreach (var child in branch.Do)
                    EmitStep(new BranchSink(bb), child, ctx);
            });
        }

        if (step.Else != null)
            d.Else(bb =>
            {
                foreach (var child in step.Else.Do)
                    EmitStep(new BranchSink(bb), child, ctx);
            });
    }

    private void EmitRepeat(RepeatBuilder r, StepDefinition step, BuildContext ctx)
    {
        if (step.Do.Count == 0)
            throw new WorkflowDefinitionException(
                $"Repeat '{step.Repeat}' must declare a non-empty 'do' body.");

        var guard = _guards.Compile(step.While);
        r.While(guard, bb =>
        {
            foreach (var child in step.Do)
                EmitStep(new BranchSink(bb), child, ctx);
        });
    }

    private static string Require(string? value, string stepName, string field)
        => string.IsNullOrWhiteSpace(value)
            ? throw new WorkflowDefinitionException($"Step '{stepName}': '{field}' is required for a message-kind activity.")
            : value;

    private static StepKind Classify(StepDefinition step)
    {
        var keys = 0;
        if (!string.IsNullOrWhiteSpace(step.Activity)) keys++;
        if (!string.IsNullOrWhiteSpace(step.Decision)) keys++;
        if (!string.IsNullOrWhiteSpace(step.Repeat)) keys++;

        if (keys > 1)
            throw new WorkflowDefinitionException(
                $"Step '{step.Name ?? step.Decision ?? step.Repeat}' sets more than one of " +
                "'activity'/'decision'/'repeat'; a step has exactly one type.");

        if (!string.IsNullOrWhiteSpace(step.Activity)) return StepKind.Activity;
        if (!string.IsNullOrWhiteSpace(step.Decision)) return StepKind.Decision;
        if (!string.IsNullOrWhiteSpace(step.Repeat)) return StepKind.Repeat;

        throw new WorkflowDefinitionException(
            "Step has no recognized type key. Expected one of: 'activity', 'decision', 'repeat'.");
    }

    private enum StepKind { Activity, Decision, Repeat }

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
    }

    private sealed class RootSink(ActivityWorkflowBuilder b) : IStepSink
    {
        public void Activity(Activity a) => b.Activity(a);
        public void ManualActivity(Activity a, string role) => b.ManualActivity(a, role);
        public void MessageActivity(Activity a, string t, string k) => b.MessageActivity(a, t, k);
        public void TimedActivity(Activity a, TimeSpan delay) => b.TimedActivity(a, delay);
        public void Decision(string id, Action<DecisionBuilder> c) => b.Decision(id, c);
        public void Repeat(string id, Action<RepeatBuilder> c) => b.Repeat(id, c);
    }

    private sealed class BranchSink(BranchBuilder b) : IStepSink
    {
        public void Activity(Activity a) => b.Activity(a);
        public void ManualActivity(Activity a, string role) => b.ManualActivity(a, role);
        public void MessageActivity(Activity a, string t, string k) => b.MessageActivity(a, t, k);
        public void TimedActivity(Activity a, TimeSpan delay) => b.TimedActivity(a, delay);
        public void Decision(string id, Action<DecisionBuilder> c) => b.Decision(id, c);
        public void Repeat(string id, Action<RepeatBuilder> c) => b.Repeat(id, c);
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
