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
/// This is the activity + decision slice. Fork / Repeat / Recover / Receive / SubWorkflow plug in
/// at the same dispatch points (<see cref="EmitInto"/>).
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

        foreach (var step in def.Steps)
            EmitTop(builder, step, ctx);

        var net = builder.Build();

        // Stable ids mean transition id == step name, so config registers by name post-build.
        foreach (var (name, config) in ctx.Configs)
            if (config.Count > 0)
                net.RegisterTransitionConfig(name, config);

        return net;
    }

    // Top-level steps build against the root ActivityWorkflowBuilder.
    private void EmitTop(ActivityWorkflowBuilder b, StepDefinition step, BuildContext ctx)
    {
        switch (Kind(step))
        {
            case StepKind.Activity:
                b.Activity(BuildActivityStep(step, ctx));
                break;
            case StepKind.Decision:
                ctx.ClaimName(step.Decision!, "decision");
                b.Decision(step.Decision!, d => EmitDecision(d, step, ctx));
                break;
        }
    }

    // Nested steps (decision branch bodies) build against a BranchBuilder. Same dispatch as the
    // top level — this is where Fork/Repeat/etc. recursion will hang once added.
    private void EmitInto(BranchBuilder b, StepDefinition step, BuildContext ctx)
    {
        switch (Kind(step))
        {
            case StepKind.Activity:
                b.Activity(BuildActivityStep(step, ctx));
                break;
            case StepKind.Decision:
                ctx.ClaimName(step.Decision!, "decision");
                b.Decision(step.Decision!, d => EmitDecision(d, step, ctx));
                break;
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
                    EmitInto(bb, child, ctx);
            });
        }

        if (step.Else != null)
            d.Else(bb =>
            {
                foreach (var child in step.Else.Do)
                    EmitInto(bb, child, ctx);
            });
    }

    private Activity BuildActivityStep(StepDefinition step, BuildContext ctx)
    {
        if (string.IsNullOrWhiteSpace(step.Name))
            throw new WorkflowDefinitionException(
                $"Activity step '{step.Activity}' is missing a required unique 'name'.");

        ctx.ClaimName(step.Name, "activity");

        var kind = (step.Kind ?? "automatic").ToLowerInvariant();
        if (kind != "automatic")
            throw new WorkflowDefinitionException(
                $"Step '{step.Name}': kind '{step.Kind}' is not supported in this slice (automatic activities + decisions only).");

        var activity = _registry.Create(step.Activity!);
        activity.Id = step.Name;                 // drives the deterministic transition id
        ctx.Configs.Add((step.Name, step.With));
        return activity;
    }

    private static StepKind Kind(StepDefinition step)
    {
        var hasActivity = !string.IsNullOrWhiteSpace(step.Activity);
        var hasDecision = !string.IsNullOrWhiteSpace(step.Decision);

        if (hasActivity && hasDecision)
            throw new WorkflowDefinitionException(
                $"Step '{step.Name ?? step.Decision}' sets both 'activity' and 'decision'; a step has exactly one type.");
        if (hasActivity) return StepKind.Activity;
        if (hasDecision) return StepKind.Decision;

        throw new WorkflowDefinitionException(
            "Step has no recognized type key. Expected one of: 'activity', 'decision'.");
    }

    private enum StepKind { Activity, Decision }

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
