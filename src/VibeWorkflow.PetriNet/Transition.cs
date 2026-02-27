using System;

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
    /// Check if this transition is enabled (all input places have sufficient tokens)
    /// </summary>
    public bool IsEnabled()
    {
        // Check all incoming arcs
        foreach (var arc in IncomingArcs)
        {
            if (arc.Source is not Place sourcePlace)
            {
                throw new InvalidOperationException(
                    $"Transition '{Id}' has incoming arc from non-Place node '{arc.Source.Id}'");
            }

            // Check if arc can transfer (has enough tokens)
            if (!arc.CanTransfer(sourcePlace))
            {
                return false;
            }
        }

        return IncomingArcs.Count > 0; // Must have at least one input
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
    /// Fire this transition (consume input tokens, produce output tokens)
    /// </summary>
    public void Fire()
    {
        if (!IsEnabled())
        {
            throw new InvalidOperationException(
                $"Transition '{Id}' is not enabled and cannot fire");
        }

        // Consume tokens from input places
        foreach (var arc in IncomingArcs)
        {
            var sourcePlace = (Place)arc.Source;
            var targetPlace = this; // Intermediate - tokens are consumed

            // For normal arcs, consume tokens
            if (arc is NormalArc)
            {
                sourcePlace.RemoveTokens(arc.Weight);
            }
            // Inhibitor and Read arcs don't consume
            // Reset arcs clear the place
            else if (arc is ResetArc)
            {
                sourcePlace.Clear();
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

            // Produce tokens based on arc type
            if (arc is NormalArc)
            {
                targetPlace.AddTokens(arc.Weight);
            }
            // Other arc types handle token production in their Transfer method
        }
    }

    public override string ToString()
    {
        return $"{GetType().Name}({Id}, enabled={IsEnabled()})";
    }
}

/// <summary>
/// Automatic transition - fires immediately when enabled
/// </summary>
public class AutomaticTransition : Transition
{
    /// <summary>
    /// Whether this transition should auto-execute when enabled
    /// </summary>
    public bool AutoExecute { get; set; } = true;
}

/// <summary>
/// Manual transition - requires explicit user action
/// </summary>
public class ManualTransition : Transition
{
    /// <summary>
    /// Required role/permission to execute this transition
    /// </summary>
    public string? RequiredRole { get; set; }
}

/// <summary>
/// Timed transition - fires after a delay or at scheduled time
/// </summary>
public class TimedTransition : Transition
{
    /// <summary>
    /// Delay before transition fires
    /// </summary>
    public TimeSpan Delay { get; set; }

    /// <summary>
    /// Specific time when transition should fire
    /// </summary>
    public DateTime? ScheduledTime { get; set; }
}

/// <summary>
/// Message transition - waits for external message/event
/// </summary>
public class MessageTransition : Transition
{
    /// <summary>
    /// Type of message to wait for
    /// </summary>
    public string MessageType { get; set; } = string.Empty;

    /// <summary>
    /// Correlation key to match incoming messages
    /// </summary>
    public string? CorrelationKey { get; set; }
}

/// <summary>
/// Sub-workflow transition - executes a nested workflow
/// </summary>
public class SubWorkflowTransition : Transition
{
    /// <summary>
    /// ID of the sub-workflow to execute
    /// </summary>
    public string SubWorkflowId { get; set; } = string.Empty;

    /// <summary>
    /// Whether to wait for sub-workflow completion
    /// </summary>
    public bool WaitForCompletion { get; set; } = true;
}
