using System;
using System.Collections.Generic;
using System.Linq;
using Marcato.PetriNet;

namespace Marcato.WorkflowNet;

/// <summary>
/// Workflow net specialization of a Petri net
/// </summary>
public class WorkflowNet : Marcato.PetriNet.PetriNet
{
    /// <summary>
    /// Maps transition IDs to their corresponding activity instances
    /// </summary>
    private readonly Dictionary<string, Activity> _transitionActivities = new();

    /// <summary>
    /// Maps transition IDs to the static per-step config declared in the workflow definition.
    /// Surfaced to the activity via <see cref="IActivityContext.Config"/>.
    /// </summary>
    private readonly Dictionary<string, IReadOnlyDictionary<string, object>> _transitionConfig = new();

    /// <summary>
    /// Maps transition IDs to a per-step execution timeout. The engine cancels the activity (and
    /// fails the step) if it runs longer than this.
    /// </summary>
    private readonly Dictionary<string, System.TimeSpan> _transitionTimeout = new();

    /// <summary>
    /// Source place (unique start place)
    /// </summary>
    public SourcePlace? SourcePlace => Places.OfType<SourcePlace>().FirstOrDefault();

    /// <summary>
    /// Sink place (unique end place)
    /// </summary>
    public SinkPlace? SinkPlace => Places.OfType<SinkPlace>().FirstOrDefault();

    /// <summary>
    /// Register an activity for a specific transition
    /// </summary>
    public void RegisterTransitionActivity(string transitionId, Activity activity)
    {
        _transitionActivities[transitionId] = activity;
    }

    /// <summary>
    /// Get the activity associated with a transition, if any
    /// </summary>
    public Activity? GetTransitionActivity(string transitionId)
    {
        _transitionActivities.TryGetValue(transitionId, out var activity);
        return activity;
    }

    /// <summary>
    /// Register the static config for a transition (the step's <c>with:</c> block).
    /// </summary>
    public void RegisterTransitionConfig(string transitionId, IReadOnlyDictionary<string, object> config)
    {
        _transitionConfig[transitionId] = config;
    }

    /// <summary>
    /// Get the static config associated with a transition, if any.
    /// </summary>
    public IReadOnlyDictionary<string, object>? GetTransitionConfig(string transitionId)
    {
        _transitionConfig.TryGetValue(transitionId, out var config);
        return config;
    }

    /// <summary>Register a per-step execution timeout for a transition.</summary>
    public void RegisterTransitionTimeout(string transitionId, System.TimeSpan timeout)
    {
        _transitionTimeout[transitionId] = timeout;
    }

    /// <summary>Get the execution timeout for a transition, or null if none was set.</summary>
    public System.TimeSpan? GetTransitionTimeout(string transitionId)
        => _transitionTimeout.TryGetValue(transitionId, out var timeout) ? timeout : null;

    /// <summary>
    /// Determine if this Petri net satisfies WF-net structural properties
    /// </summary>
    public bool IsWorkflowNet()
    {
        return ValidateWorkflowNet().IsValid;
    }

    /// <summary>
    /// Validate WF-net structural properties
    /// </summary>
    public WorkflowNetValidationResult ValidateWorkflowNet()
    {
        var issues = new List<string>();

        var sourcePlaces = Places.OfType<SourcePlace>().ToList();
        var sinkPlaces = Places.OfType<SinkPlace>().ToList();

        if (sourcePlaces.Count != 1)
        {
            issues.Add($"WF-net must have exactly one SourcePlace, found {sourcePlaces.Count}");
        }

        if (sinkPlaces.Count != 1)
        {
            issues.Add($"WF-net must have exactly one SinkPlace, found {sinkPlaces.Count}");
        }

        var source = sourcePlaces.Count == 1 ? sourcePlaces[0] : null;
        var sink = sinkPlaces.Count == 1 ? sinkPlaces[0] : null;

        if (source != null && source.IncomingArcs.Any())
        {
            issues.Add($"SourcePlace '{source.Id}' must have no incoming arcs");
        }

        if (sink != null && sink.OutgoingArcs.Any())
        {
            issues.Add($"SinkPlace '{sink.Id}' must have no outgoing arcs");
        }

        // Reset-net semantics: a reset arc never gates enabling, so a transition whose
        // only inputs are reset and/or inhibitor arcs has no real trigger and would
        // either deadlock or (for reset-only) be perpetually enabled. Flag it here so
        // the modeling error surfaces at build time rather than at runtime.
        foreach (var transition in Transitions)
        {
            var incoming = transition.IncomingArcs;
            if (incoming.Count > 0 && !incoming.Any(a => a is NormalArc or ReadArc))
            {
                issues.Add(
                    $"Transition '{transition.Id}' has only reset/inhibitor inputs and no " +
                    "normal or read trigger arc; it can never fire");
            }
        }

        if (source != null && sink != null)
        {
            var nodes = GetAllNodes();
            var reachableFromSource = GetReachableFrom(source);
            var canReachSink = GetNodesThatCanReach(sink);

            foreach (var node in nodes)
            {
                var onPath = reachableFromSource.Contains(node) && canReachSink.Contains(node);
                if (!onPath)
                {
                    issues.Add($"Node '{node.Id}' is not on a path from source to sink");
                }
            }
        }

        return new WorkflowNetValidationResult
        {
            IsValid = issues.Count == 0,
            Issues = issues
        };
    }

    /// <summary>
    /// Verify behavioural WF-net soundness (van der Aalst Definition 7): proper option to
    /// complete, proper completion, and no dead transitions. This is the behavioural complement
    /// to <see cref="ValidateWorkflowNet"/>'s structural check. See <see cref="SoundnessVerifier"/>
    /// for the method, the data-abstraction semantics of a verdict, and its limits.
    /// </summary>
    public SoundnessReport VerifySoundness(int maxStates = SoundnessVerifier.DefaultMaxStates)
        => new SoundnessVerifier().Verify(this, maxStates);

    private IReadOnlyCollection<Node> GetAllNodes()
    {
        return Places.Cast<Node>().Concat(Transitions).ToList();
    }

    private HashSet<Node> GetReachableFrom(Node start)
    {
        var visited = new HashSet<Node>();
        var queue = new Queue<Node>();

        visited.Add(start);
        queue.Enqueue(start);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var arc in current.OutgoingArcs)
            {
                var next = arc.Target;
                if (visited.Add(next))
                {
                    queue.Enqueue(next);
                }
            }
        }

        return visited;
    }

    private HashSet<Node> GetNodesThatCanReach(Node target)
    {
        var visited = new HashSet<Node>();
        var queue = new Queue<Node>();

        visited.Add(target);
        queue.Enqueue(target);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var arc in current.IncomingArcs)
            {
                var prev = arc.Source;
                if (visited.Add(prev))
                {
                    queue.Enqueue(prev);
                }
            }
        }

        return visited;
    }

    /// <summary>
    /// Export the Petri net structure as YAML for debugging
    /// </summary>
    public string ToYaml()
    {
        var yaml = new System.Text.StringBuilder();
        yaml.AppendLine("workflow:");
        yaml.AppendLine($"  id: {Id}");
        yaml.AppendLine();
        
        yaml.AppendLine("places:");
        foreach (var place in Places.OrderBy(p => p.Id))
        {
            string placeType;
            if (place is SourcePlace)
                placeType = "Source";
            else if (place is SinkPlace)
                placeType = "Sink";
            else
                placeType = "Normal";
                
            yaml.AppendLine($"  - id: {place.Id}");
            yaml.AppendLine($"    type: {placeType}");
        }
        yaml.AppendLine();
        
        yaml.AppendLine("transitions:");
        foreach (var transition in Transitions.OrderBy(t => t.Id))
        {
            yaml.AppendLine($"  - id: {transition.Id}");
            var activity = GetTransitionActivity(transition.Id);
            if (activity != null)
            {
                yaml.AppendLine($"    activity: {activity.GetType().Name}");
            }
        }
        yaml.AppendLine();
        
        yaml.AppendLine("arcs:");
        foreach (var arc in Arcs.OrderBy(a => a.Source.Id).ThenBy(a => a.Target.Id))
        {
            yaml.AppendLine($"  - source: {arc.Source.Id}");
            yaml.AppendLine($"    target: {arc.Target.Id}");
            yaml.AppendLine($"    type: {arc.GetType().Name}");
            if (arc.Guard != null)
            {
                yaml.AppendLine($"    guarded: true");
            }
        }
        
        return yaml.ToString();
    }
}

/// <summary>
/// Result of WF-net validation
/// </summary>
public class WorkflowNetValidationResult
{
    public bool IsValid { get; init; }
    public IReadOnlyList<string> Issues { get; init; } = Array.Empty<string>();
}
