using System;
using System.Collections.Generic;
using System.Linq;

namespace VibeWorkflow.PetriNet;

/// <summary>
/// Abstract base class for Petri net nodes (Places and Transitions)
/// </summary>
public abstract class Node
{
    private readonly List<Arc> _incomingArcs = new();
    private readonly List<Arc> _outgoingArcs = new();

    /// <summary>
    /// Unique identifier for this node
    /// </summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>
    /// Human-readable name
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Reference to the parent Petri net
    /// </summary>
    public PetriNet? ParentNet { get; internal set; }

    /// <summary>
    /// Read-only collection of incoming arcs
    /// </summary>
    public IReadOnlyList<Arc> IncomingArcs => _incomingArcs.AsReadOnly();

    /// <summary>
    /// Read-only collection of outgoing arcs
    /// </summary>
    public IReadOnlyList<Arc> OutgoingArcs => _outgoingArcs.AsReadOnly();

    /// <summary>
    /// Add an incoming arc to this node
    /// </summary>
    internal void AddIncomingArc(Arc arc)
    {
        if (!_incomingArcs.Contains(arc))
        {
            _incomingArcs.Add(arc);
        }
    }

    /// <summary>
    /// Add an outgoing arc from this node
    /// </summary>
    internal void AddOutgoingArc(Arc arc)
    {
        if (!_outgoingArcs.Contains(arc))
        {
            _outgoingArcs.Add(arc);
        }
    }

    /// <summary>
    /// Remove an incoming arc from this node
    /// </summary>
    internal bool RemoveIncomingArc(Arc arc)
    {
        return _incomingArcs.Remove(arc);
    }

    /// <summary>
    /// Remove an outgoing arc from this node
    /// </summary>
    internal bool RemoveOutgoingArc(Arc arc)
    {
        return _outgoingArcs.Remove(arc);
    }

    public override string ToString()
    {
        return $"{GetType().Name}({Id})";
    }
}
