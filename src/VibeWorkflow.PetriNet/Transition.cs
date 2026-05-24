using System;
using System.Linq;

namespace VibeWorkflow.PetriNet;

/// <summary>
/// Abstract base class for transitions in a Petri net
/// </summary>
public abstract class Transition : Node
{
    /// <summary>
    /// Optional timeout for transition execution
    /// </summary>
    public TimeSpan? Timeout { get; set; }

    /// <summary>
    /// Check if this transition is enabled.
    ///
    /// Reset-net semantics: a <see cref="ResetArc"/> never participates in enabling — it
    /// only drains its place when the transition fires. Enabling is decided by the normal
    /// and read input arcs (which must have sufficient tokens) and the inhibitor arcs
    /// (whose thresholds must hold). A transition whose only inputs are reset and/or
    /// inhibitor arcs has no real trigger and is therefore never enabled (otherwise a
    /// reset-only transition would fire perpetually).
    /// </summary>
    public bool IsEnabled(Marking marking)
    {
        ArgumentNullException.ThrowIfNull(marking);
        var hasEnablingArc = false;

        foreach (var arc in IncomingArcs)
        {
            if (arc.Source is not Place sourcePlace)
            {
                throw new InvalidOperationException(
                    $"Transition '{Id}' has incoming arc from non-Place node '{arc.Source.Id}'");
            }

            // Reset arcs do not gate enabling — they fire-and-clear only.
            if (arc is ResetArc)
            {
                continue;
            }

            if (arc is NormalArc or ReadArc)
            {
                hasEnablingArc = true;
            }

            // Normal/Read need enough tokens; Inhibitor needs its threshold to hold.
            if (!arc.CanTransfer(marking.CountAt(sourcePlace)))
            {
                return false;
            }
        }

        // Must have at least one real trigger (normal or read input).
        return hasEnablingArc;
    }

    /// <summary>
    /// Guard condition that must be true for transition to fire
    /// </summary>
    public virtual bool Guard(IDictionary<string, object> context)
    {
        // Default: no guard condition
        return true;
    }

    /// <summary>
    /// Fire this transition against a marking: consume input tokens, produce output tokens.
    /// Mutates the supplied <paramref name="marking"/> in place.
    /// </summary>
    public void Fire(Marking marking)
    {
        ArgumentNullException.ThrowIfNull(marking);

        if (!IsEnabled(marking))
        {
            throw new InvalidOperationException(
                $"Transition '{Id}' is not enabled and cannot fire");
        }

        // Consume tokens from input places
        foreach (var arc in IncomingArcs)
        {
            var sourcePlace = (Place)arc.Source;

            // For normal arcs, consume tokens
            if (arc is NormalArc)
            {
                marking.RemoveTokens(sourcePlace, arc.Weight);
            }
            // Inhibitor and Read arcs don't consume
            // Reset arcs clear the place
            else if (arc is ResetArc)
            {
                marking.Clear(sourcePlace);
            }
        }

        // Produce tokens in output places
        foreach (var arc in OutgoingArcs)
        {
            if (arc.Target is not Place targetPlace)
            {
                throw new InvalidOperationException(
                    $"Transition '{Id}' has outgoing arc to non-Place node '{arc.Target.Id}'");
            }

            // Only normal output arcs produce tokens. Reset/Read/Inhibitor arcs are
            // input-side constructs and carry no output-production semantics here.
            if (arc is NormalArc)
            {
                marking.AddTokens(targetPlace, arc.Weight);
            }
        }
    }

    public override string ToString()
    {
        return $"{GetType().Name}({Id})";
    }
}

/// <summary>
/// Automatic transition - fires immediately when enabled.
///
/// This is the fundamental Petri-net transition: enabled implies fireable. Workflow-orchestration
/// transition kinds that wait for an external trigger (message / manual / timed) live in the
/// VibeWorkflow.WorkflowNet layer, not in the formal core.
/// </summary>
public class AutomaticTransition : Transition
{
    /// <summary>
    /// Whether this transition should auto-execute when enabled
    /// </summary>
    public bool AutoExecute { get; set; } = true;
}
