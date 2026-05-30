using System.Collections.Generic;

namespace Marcato.WorkflowNet.Serialization;

/// <summary>
/// Root of a serialized workflow definition. Maps 1:1 to the YAML document.
///
/// This is the *authoring* model — the structured tree of intent (activities, decisions, …) — not
/// the expanded Petri net. <see cref="WorkflowDefinitionLoader"/> re-runs the builder over it, so
/// the synthetic places/transitions the builder generates never appear here.
/// </summary>
public sealed class WorkflowDefinition
{
    /// <summary>Workflow name. Also the net name.</summary>
    public string Name { get; set; } = "";

    /// <summary>Schema/shape version. Bumped when the structure changes; in-flight instances pin it.</summary>
    public int Version { get; set; } = 1;

    /// <summary>Top-level step sequence.</summary>
    public List<StepDefinition> Steps { get; set; } = new();
}

/// <summary>
/// One node in a step sequence. The node kind is identified by which discriminator key is set —
/// exactly one of <see cref="Activity"/> or <see cref="Decision"/> in this slice. (Fork / Repeat /
/// Recover / Receive / SubWorkflow will add their own discriminators later.)
/// </summary>
public sealed class StepDefinition
{
    // --- discriminators (exactly one expected) -------------------------------------------------

    /// <summary>Activity class name, resolved through the <see cref="ActivityRegistry"/> allow-list.</summary>
    public string? Activity { get; set; }

    /// <summary>Decision (XOR) node name.</summary>
    public string? Decision { get; set; }

    // --- common --------------------------------------------------------------------------------

    /// <summary>
    /// Unique name across the whole definition. Drives the deterministic transition id, so it must
    /// be stable across edits if the workflow has live instances. Required on an activity step.
    /// </summary>
    public string? Name { get; set; }

    // --- activity fields -----------------------------------------------------------------------

    /// <summary>automatic (default) | manual | message | timed.</summary>
    public string? Kind { get; set; }

    /// <summary>Static per-step config, surfaced via <see cref="IActivityContext.Config"/>.</summary>
    public Dictionary<string, object> With { get; set; } = new();

    // --- decision fields -----------------------------------------------------------------------

    /// <summary>Conditional branches, evaluated in order (guards may overlap; first-match wins).</summary>
    public List<BranchDefinition> Branches { get; set; } = new();

    /// <summary>Fallback branch taken when no <see cref="BranchDefinition.When"/> matches.</summary>
    public ElseDefinition? Else { get; set; }
}

/// <summary>A guarded decision branch: run <see cref="Do"/> when <see cref="When"/> evaluates true.</summary>
public sealed class BranchDefinition
{
    /// <summary>Sandboxed guard expression over token data. See <see cref="GuardCompiler"/>.</summary>
    public string? When { get; set; }

    /// <summary>Nested step sequence for this branch.</summary>
    public List<StepDefinition> Do { get; set; } = new();
}

/// <summary>The else/otherwise branch of a decision.</summary>
public sealed class ElseDefinition
{
    /// <summary>Nested step sequence for the fallback branch.</summary>
    public List<StepDefinition> Do { get; set; } = new();
}
