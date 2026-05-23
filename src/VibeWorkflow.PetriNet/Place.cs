using System;
using System.Collections.Generic;
using System.Linq;

namespace VibeWorkflow.PetriNet;

/// <summary>
/// Abstract base class for places in a Petri net.
///
/// A place is pure topology: identity, connectivity (via <see cref="Node"/>), and an
/// optional capacity constraint. Token state lives in a <see cref="Marking"/>, not here,
/// so a single place instance can participate in many concurrent executions.
/// </summary>
public abstract class Place : Node
{
    /// <summary>
    /// Maximum number of tokens this place can hold in any marking (0 = unlimited).
    /// Enforced by <see cref="Marking.Add"/>.
    /// </summary>
    public int Capacity { get; set; } = 0;

    public override string ToString()
    {
        return $"{GetType().Name}({Id})";
    }
}

/// <summary>
/// Standard place for holding tokens
/// </summary>
public class NormalPlace : Place
{
    // Inherits default behavior
}

/// <summary>
/// Source place - initial place in a workflow net (no incoming arcs)
/// </summary>
public class SourcePlace : Place
{
    public bool IsWFNetSource()
    {
        return !IncomingArcs.Any();
    }
}

/// <summary>
/// Sink place - final place in a workflow net (no outgoing arcs)
/// </summary>
public class SinkPlace : Place
{
    public bool IsWFNetSink()
    {
        return !OutgoingArcs.Any();
    }
}

/// <summary>
/// Implicit place - auto-generated for workflow patterns
/// </summary>
public class ImplicitPlace : Place
{
    /// <summary>
    /// Context describing why this place was created
    /// </summary>
    public string? PatternContext { get; set; }
}
