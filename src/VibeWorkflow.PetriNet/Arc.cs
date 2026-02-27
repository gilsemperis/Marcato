using System;
using System.Collections.Generic;

namespace VibeWorkflow.PetriNet;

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
    /// String-based condition for serialization (YAML/JSON)
    /// </summary>
    public string? Condition { get; set; }

    /// <summary>
    /// Lambda-based guard for code-based workflows
    /// </summary>
    public Func<IDictionary<string, object>, bool>? Guard { get; set; }

    /// <summary>
    /// Evaluate whether this arc's condition is satisfied
    /// </summary>
    public bool Evaluate(IDictionary<string, object> context)
    {
        // Prefer lambda guard if provided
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

        // Fall back to string condition
        if (!string.IsNullOrEmpty(Condition))
        {
            return EvaluateStringCondition(Condition, context);
        }

        // No guard = always true
        return true;
    }

    /// <summary>
    /// Evaluate string-based conditions (to be implemented with expression engine)
    /// </summary>
    private bool EvaluateStringCondition(string condition, IDictionary<string, object> context)
    {
        // TODO: Implement string expression evaluation
        // For now, throw to indicate this needs implementation
        throw new NotImplementedException(
            "String-based arc conditions require expression evaluation engine. " +
            "Use Guard (lambda) instead for now.");
    }

    /// <summary>
    /// Check if tokens can be transferred through this arc
    /// </summary>
    public abstract bool CanTransfer(Place place);

    /// <summary>
    /// Transfer tokens through this arc
    /// </summary>
    public abstract void Transfer(Place source, Place target, int tokenCount);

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
    public override bool CanTransfer(Place place)
    {
        return place.TokenCount >= Weight;
    }

    public override void Transfer(Place source, Place target, int tokenCount)
    {
        if (tokenCount < 0)
        {
            throw new ArgumentException("Token count cannot be negative", nameof(tokenCount));
        }

        if (!CanTransfer(source))
        {
            throw new InvalidOperationException(
                $"Cannot transfer through arc: source place '{source.Id}' has insufficient tokens");
        }

        // Remove tokens from source
        var tokensToTransfer = source.Tokens.Take(tokenCount).ToList();
        foreach (var token in tokensToTransfer)
        {
            source.RemoveToken(token);
            target.AddToken(token);
        }
    }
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

    public override bool CanTransfer(Place place)
    {
        // Inhibitor arc is "active" when place has FEW tokens
        return place.TokenCount <= InhibitorThreshold;
    }

    public override void Transfer(Place source, Place target, int tokenCount)
    {
        // Inhibitor arcs don't transfer tokens - they only affect enablement
        // When transition fires, inhibitor arcs just need to be checked (CanTransfer)
        // No actual token movement
    }
}

/// <summary>
/// Reset arc - removes all tokens from source place
/// </summary>
public class ResetArc : Arc
{
    /// <summary>
    /// Whether to preserve token data when resetting
    /// </summary>
    public bool PreserveTokenData { get; set; } = false;

    public override bool CanTransfer(Place place)
    {
        // Reset arc can always fire
        return true;
    }

    public override void Transfer(Place source, Place target, int tokenCount)
    {
        // Remove ALL tokens from source (ignoring tokenCount parameter)
        source.Clear();
    }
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

    public override bool CanTransfer(Place place)
    {
        return place.TokenCount >= Weight;
    }

    public override void Transfer(Place source, Place target, int tokenCount)
    {
        // Read arc doesn't move tokens - just checks they exist
        // If CreateCopy is true, we duplicate tokens to target without removing from source
        if (CreateCopy)
        {
            var tokensToRead = source.Tokens.Take(tokenCount).ToList();
            foreach (var token in tokensToRead)
            {
                var copy = token.Clone();
                target.AddToken(copy);
            }
        }
        // Otherwise, no action needed - tokens stay in source
    }
}
