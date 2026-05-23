using System;
using System.Collections.Generic;
using System.Linq;

namespace VibeWorkflow.PetriNet;

/// <summary>
/// Represents a Petri net with places, transitions, and arcs
/// </summary>
public class PetriNet
{
    private readonly List<Place> _places = new();
    private readonly List<Transition> _transitions = new();
    private readonly List<Arc> _arcs = new();

    /// <summary>
    /// Unique identifier for this Petri net
    /// </summary>
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>
    /// Name of this Petri net
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Read-only collection of places
    /// </summary>
    public IReadOnlyList<Place> Places => _places.AsReadOnly();

    /// <summary>
    /// Read-only collection of transitions
    /// </summary>
    public IReadOnlyList<Transition> Transitions => _transitions.AsReadOnly();

    /// <summary>
    /// Read-only collection of arcs
    /// </summary>
    public IReadOnlyList<Arc> Arcs => _arcs.AsReadOnly();

    /// <summary>
    /// Add a place to the Petri net. Initial tokens are a marking concern, not a
    /// topology concern — seed them into a <see cref="Marking"/> instead.
    /// </summary>
    public TPlace AddPlace<TPlace>(string id) where TPlace : Place, new()
    {
        ArgumentNullException.ThrowIfNull(id);

        if (_places.Any(p => p.Id == id))
        {
            throw new InvalidOperationException($"Place with ID '{id}' already exists");
        }

        var place = new TPlace { Id = id, ParentNet = this };
        _places.Add(place);
        return place;
    }

    /// <summary>
    /// Add a transition to the Petri net
    /// </summary>
    public TTransition AddTransition<TTransition>(string id) where TTransition : Transition, new()
    {
        ArgumentNullException.ThrowIfNull(id);

        if (_transitions.Any(t => t.Id == id))
        {
            throw new InvalidOperationException($"Transition with ID '{id}' already exists");
        }

        var transition = new TTransition { Id = id, ParentNet = this };
        _transitions.Add(transition);
        return transition;
    }

    /// <summary>
    /// Add an arc connecting two nodes
    /// </summary>
    public TArc AddArc<TArc>(Node source, Node target, int weight = 1) where TArc : Arc, new()
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        // Validate arc is valid (Place -> Transition or Transition -> Place)
        if ((source is Place && target is Place) ||
            (source is Transition && target is Transition))
        {
            throw new InvalidOperationException(
                "Arcs must connect Place to Transition or Transition to Place");
        }

        if (weight < 1)
        {
            throw new ArgumentException("Arc weight must be at least 1", nameof(weight));
        }

        var arc = new TArc
        {
            Source = source,
            Target = target,
            Weight = weight
        };

        _arcs.Add(arc);
        source.AddOutgoingArc(arc);
        target.AddIncomingArc(arc);

        return arc;
    }

    /// <summary>
    /// Add an arc by node IDs
    /// </summary>
    public TArc AddArc<TArc>(string sourceId, string targetId, int weight = 1) where TArc : Arc, new()
    {
        var source = GetNode(sourceId);
        var target = GetNode(targetId);
        return AddArc<TArc>(source, target, weight);
    }

    /// <summary>
    /// Remove a place from the Petri net
    /// </summary>
    public bool RemovePlace(Place place)
    {
        ArgumentNullException.ThrowIfNull(place);

        if (!_places.Remove(place))
        {
            return false;
        }

        // Remove all arcs connected to this place
        var connectedArcs = _arcs
            .Where(a => a.Source == place || a.Target == place)
            .ToList();

        foreach (var arc in connectedArcs)
        {
            RemoveArc(arc);
        }

        place.ParentNet = null;
        return true;
    }

    /// <summary>
    /// Remove a transition from the Petri net
    /// </summary>
    public bool RemoveTransition(Transition transition)
    {
        ArgumentNullException.ThrowIfNull(transition);

        if (!_transitions.Remove(transition))
        {
            return false;
        }

        // Remove all arcs connected to this transition
        var connectedArcs = _arcs
            .Where(a => a.Source == transition || a.Target == transition)
            .ToList();

        foreach (var arc in connectedArcs)
        {
            RemoveArc(arc);
        }

        transition.ParentNet = null;
        return true;
    }

    /// <summary>
    /// Remove an arc from the Petri net
    /// </summary>
    public bool RemoveArc(Arc arc)
    {
        ArgumentNullException.ThrowIfNull(arc);

        if (!_arcs.Remove(arc))
        {
            return false;
        }

        arc.Source.RemoveOutgoingArc(arc);
        arc.Target.RemoveIncomingArc(arc);
        return true;
    }

    /// <summary>
    /// Get a node (place or transition) by ID
    /// </summary>
    public Node GetNode(string id)
    {
        var node = _places.FirstOrDefault(p => p.Id == id) as Node
                   ?? _transitions.FirstOrDefault(t => t.Id == id);

        if (node == null)
        {
            throw new KeyNotFoundException($"Node with ID '{id}' not found");
        }

        return node;
    }

    /// <summary>
    /// Get a place by ID
    /// </summary>
    public Place GetPlace(string id)
    {
        var place = _places.FirstOrDefault(p => p.Id == id);
        if (place == null)
        {
            throw new KeyNotFoundException($"Place with ID '{id}' not found");
        }
        return place;
    }

    /// <summary>
    /// Get a transition by ID
    /// </summary>
    public Transition GetTransition(string id)
    {
        var transition = _transitions.FirstOrDefault(t => t.Id == id);
        if (transition == null)
        {
            throw new KeyNotFoundException($"Transition with ID '{id}' not found");
        }
        return transition;
    }

    /// <summary>
    /// Check if a transition is enabled under the given marking
    /// </summary>
    public bool IsEnabled(Transition transition, Marking marking)
    {
        ArgumentNullException.ThrowIfNull(transition);
        ArgumentNullException.ThrowIfNull(marking);
        return transition.IsEnabled(marking);
    }

    /// <summary>
    /// Get all transitions enabled under the given marking
    /// </summary>
    public IEnumerable<Transition> GetEnabledTransitions(Marking marking)
    {
        ArgumentNullException.ThrowIfNull(marking);
        return _transitions.Where(t => t.IsEnabled(marking));
    }

    /// <summary>
    /// Fire a transition against the given marking, mutating it in place
    /// </summary>
    public void FireTransition(Transition transition, Marking marking)
    {
        ArgumentNullException.ThrowIfNull(transition);
        ArgumentNullException.ThrowIfNull(marking);

        if (!_transitions.Contains(transition))
        {
            throw new InvalidOperationException(
                $"Transition '{transition.Id}' does not belong to this Petri net");
        }

        transition.Fire(marking);
    }

    /// <summary>
    /// Validate basic Petri net structure
    /// </summary>
    public ValidationResult Validate()
    {
        var issues = new List<string>();

        // Check for isolated nodes (no incoming AND no outgoing arcs)
        foreach (var place in _places)
        {
            if (!place.IncomingArcs.Any() && !place.OutgoingArcs.Any())
            {
                issues.Add($"Place '{place.Id}' is isolated (no arcs)");
            }
        }

        foreach (var transition in _transitions)
        {
            if (!transition.IncomingArcs.Any())
            {
                issues.Add($"Transition '{transition.Id}' has no input places");
            }

            if (!transition.OutgoingArcs.Any())
            {
                issues.Add($"Transition '{transition.Id}' has no output places");
            }
        }

        return new ValidationResult
        {
            IsValid = issues.Count == 0,
            Issues = issues
        };
    }

    /// <summary>
    /// Token counts for every place under the given marking (including zero-count places).
    /// </summary>
    public Dictionary<string, int> GetMarking(Marking marking)
    {
        ArgumentNullException.ThrowIfNull(marking);
        return _places.ToDictionary(p => p.Id, p => marking.CountAt(p));
    }

    /// <summary>
    /// Simulate the Petri net from the given marking until no transitions are enabled or
    /// max steps is reached. Mutates <paramref name="marking"/> in place.
    /// </summary>
    public SimulationResult Simulate(Marking marking, int maxSteps = 1000)
    {
        ArgumentNullException.ThrowIfNull(marking);
        if (maxSteps < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSteps), "Max steps must be at least 1");
        }

        var firedTransitions = new List<string>();
        var stepsExecuted = 0;

        while (stepsExecuted < maxSteps)
        {
            var enabled = GetEnabledTransitions(marking)
                .OrderBy(t => t.Id, StringComparer.Ordinal)
                .ToList();

            if (enabled.Count == 0)
            {
                break;
            }

            foreach (var transition in enabled)
            {
                if (stepsExecuted >= maxSteps)
                {
                    break;
                }

                FireTransition(transition, marking);
                firedTransitions.Add(transition.Id);
                stepsExecuted++;
            }
        }

        var hasTokensInNonTerminalPlaces = _places.Any(p => marking.CountAt(p) > 0 && p.OutgoingArcs.Any());
        var maxStepsReached = stepsExecuted >= maxSteps;
        var noEnabledTransitions = !GetEnabledTransitions(marking).Any();

        return new SimulationResult
        {
            StepsExecuted = stepsExecuted,
            FiredTransitions = firedTransitions.AsReadOnly(),
            FinalMarking = GetMarking(marking),
            MaxStepsReached = maxStepsReached,
            IsCompleted = !maxStepsReached && noEnabledTransitions && !hasTokensInNonTerminalPlaces,
            IsDeadlocked = !maxStepsReached && noEnabledTransitions && hasTokensInNonTerminalPlaces
        };
    }

    public override string ToString()
    {
        return $"PetriNet({Name ?? Id.ToString()}, P={_places.Count}, T={_transitions.Count}, A={_arcs.Count})";
    }
}

/// <summary>
/// Result of Petri net validation
/// </summary>
public class ValidationResult
{
    public bool IsValid { get; init; }
    public IReadOnlyList<string> Issues { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Result of Petri net simulation
/// </summary>
public class SimulationResult
{
    public int StepsExecuted { get; init; }
    public IReadOnlyList<string> FiredTransitions { get; init; } = Array.Empty<string>();
    public Dictionary<string, int> FinalMarking { get; init; } = new();
    public bool MaxStepsReached { get; init; }
    public bool IsCompleted { get; init; }
    public bool IsDeadlocked { get; init; }
}
