using System;
using System.Collections.Generic;

namespace Marcato.PetriNet;

/// <summary>
/// Abstract base class for arcs connecting nodes in a Petri net
/// </summary>
public abstract class Arc
{
    /// <summary>
    /// Unique identifier for this arc
    /// </summary>
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>
    /// Source node (Place or Transition)
    /// </summary>
    public Node Source { get; init; } = null!;

    /// <summary>
    /// Target node (Place or Transition)
    /// </summary>
    public Node Target { get; init; } = null!;

    /// <summary>
    /// Number of tokens consumed/produced by this arc
    /// </summary>
    public int Weight { get; set; } = 1;

    /// <summary>
    /// Reserved for future string-based conditions (YAML/JSON serialization). Not yet implemented — throws on set.
    /// Use Guard (lambda) instead.
    /// </summary>
    public string? Condition
    {
        get => null;
        set
        {
            if (value != null)
                throw new NotSupportedException(
                    $"String-based arc conditions are not yet implemented. Use the Guard property (lambda) instead.");
        }
    }

    /// <summary>
    /// Lambda-based guard for code-based workflows
    /// </summary>
    public Func<IDictionary<string, object>, bool>? Guard { get; set; }

    /// <summary>
    /// Evaluate whether this arc's condition is satisfied
    /// </summary>
    public bool Evaluate(IDictionary<string, object> context)
    {
        if (Guard != null)
        {
            try
            {
                return Guard(context);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Error evaluating guard on arc {Id}: {ex.Message}", ex);
            }
        }

        return true;
    }

    /// <summary>
    /// Whether this arc's token requirement is satisfied given the number of tokens
    /// available in its source place (read from the active <see cref="Marking"/>).
    /// </summary>
    public abstract bool CanTransfer(int availableTokens);

    public override string ToString()
    {
        return $"{GetType().Name}({Source.Id}->{Target.Id}, weight={Weight})";
    }
}

/// <summary>
/// Standard arc that consumes tokens from source and produces in target
/// </summary>
public class NormalArc : Arc
{
    public override bool CanTransfer(int availableTokens) => availableTokens >= Weight;
}

/// <summary>
/// Inhibitor arc - transition enabled only if source has &lt;= threshold tokens
/// Does not consume tokens
/// </summary>
public class InhibitorArc : Arc
{
    /// <summary>
    /// Maximum number of tokens allowed in source for arc to be enabled
    /// </summary>
    public int InhibitorThreshold { get; set; } = 0;

    // Inhibitor arc is "active" (allows firing) when its place holds FEW enough tokens.
    public override bool CanTransfer(int availableTokens) => availableTokens <= InhibitorThreshold;
}

/// <summary>
/// Reset arc - removes ALL tokens from the source place when the transition fires,
/// regardless of how many tokens are present (including zero). Never gates enabling.
/// </summary>
public class ResetArc : Arc
{
    /// <summary>
    /// When true, the data carried by the cleared tokens is captured and merged into
    /// the firing transition's input data, so the cancelling activity and downstream
    /// steps can observe what was in flight when the place was drained (useful for
    /// compensation and audit). When false, the cleared tokens are discarded.
    ///
    /// Only takes effect in the WorkflowNet engine, which has a token-data pipeline;
    /// the core <see cref="Transition.Fire(Marking)"/> path has no data merge target and
    /// always discards.
    /// </summary>
    public bool PreserveTokenData { get; set; } = false;

    // Reset arc never gates enabling; it drains its place when the transition fires.
    public override bool CanTransfer(int availableTokens) => true;
}

/// <summary>
/// Read arc (test arc) - checks for tokens but doesn't consume them
/// </summary>
public class ReadArc : Arc
{
    /// <summary>
    /// Whether to create a copy of the token when "reading"
    /// </summary>
    public bool CreateCopy { get; set; } = false;

    // Read (test) arc: requires tokens to be present but never consumes them.
    public override bool CanTransfer(int availableTokens) => availableTokens >= Weight;
}
