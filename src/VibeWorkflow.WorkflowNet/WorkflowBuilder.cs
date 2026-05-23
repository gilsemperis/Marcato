using System;
using System.Collections.Generic;
using VibeWorkflow.PetriNet;

namespace VibeWorkflow.WorkflowNet;

/// <summary>
/// Fluent builder for constructing WorkflowNets
/// </summary>
public class WorkflowBuilder
{
    private readonly WorkflowNet _net;
    private readonly Dictionary<string, Place> _places = new();
    private readonly Dictionary<string, Transition> _transitions = new();

    public WorkflowBuilder(string name)
    {
        _net = new WorkflowNet { Name = name };
    }

    /// <summary>
    /// Add a source place (workflow start point)
    /// </summary>
    public WorkflowBuilder AddSourcePlace(string id)
    {
        var place = _net.AddPlace<SourcePlace>(id);
        _places[id] = place;
        return this;
    }

    /// <summary>
    /// Add a sink place (workflow end point)
    /// </summary>
    public WorkflowBuilder AddSinkPlace(string id)
    {
        var place = _net.AddPlace<SinkPlace>(id);
        _places[id] = place;
        return this;
    }

    /// <summary>
    /// Add a normal place
    /// </summary>
    public WorkflowBuilder AddPlace(string id)
    {
        var place = _net.AddPlace<NormalPlace>(id);
        _places[id] = place;
        return this;
    }

    /// <summary>
    /// Add a place of specific type
    /// </summary>
    public WorkflowBuilder AddPlace<TPlace>(string id) where TPlace : Place, new()
    {
        var place = _net.AddPlace<TPlace>(id);
        _places[id] = place;
        return this;
    }

    /// <summary>
    /// Add an automatic transition
    /// </summary>
    public WorkflowBuilder AddTransition(string id)
    {
        var transition = _net.AddTransition<AutomaticTransition>(id);
        _transitions[id] = transition;
        return this;
    }

    /// <summary>
    /// Add a transition of specific type
    /// </summary>
    public WorkflowBuilder AddTransition<TTransition>(string id) where TTransition : Transition, new()
    {
        var transition = _net.AddTransition<TTransition>(id);
        _transitions[id] = transition;
        return this;
    }

    /// <summary>
    /// Add a manual transition with required role
    /// </summary>
    public WorkflowBuilder AddManualTransition(string id, string requiredRole)
    {
        var transition = _net.AddTransition<ManualTransition>(id);
        transition.RequiredRole = requiredRole;
        _transitions[id] = transition;
        return this;
    }

    /// <summary>
    /// Add a timed transition with delay
    /// </summary>
    public WorkflowBuilder AddTimedTransition(string id, TimeSpan delay)
    {
        var transition = _net.AddTransition<TimedTransition>(id);
        transition.Delay = delay;
        _transitions[id] = transition;
        return this;
    }

    /// <summary>
    /// Add a message transition
    /// </summary>
    public WorkflowBuilder AddMessageTransition(string id, string messageType, string correlationKey)
    {
        var transition = _net.AddTransition<MessageTransition>(id);
        transition.MessageType = messageType;
        transition.CorrelationKey = correlationKey;
        _transitions[id] = transition;
        return this;
    }

    /// <summary>
    /// Add a normal arc
    /// </summary>
    public WorkflowBuilder AddArc(string sourceId, string targetId, int weight = 1)
    {
        _net.AddArc<NormalArc>(sourceId, targetId, weight);
        return this;
    }

    /// <summary>
    /// Add a normal arc with a guard condition
    /// </summary>
    public WorkflowBuilder AddArc(string sourceId, string targetId, Func<IDictionary<string, object>, bool> guard)
    {
        var arc = _net.AddArc<NormalArc>(sourceId, targetId);
        arc.Guard = guard;
        return this;
    }

    /// <summary>
    /// Add a normal arc with weight and guard
    /// </summary>
    public WorkflowBuilder AddArc(string sourceId, string targetId, int weight, Func<IDictionary<string, object>, bool>? guard)
    {
        var arc = _net.AddArc<NormalArc>(sourceId, targetId, weight);
        if (guard != null)
        {
            arc.Guard = guard;
        }
        return this;
    }

    /// <summary>
    /// Add an arc of specific type
    /// </summary>
    public WorkflowBuilder AddArc<TArc>(string sourceId, string targetId, int weight = 1) where TArc : Arc, new()
    {
        _net.AddArc<TArc>(sourceId, targetId, weight);
        return this;
    }

    /// <summary>
    /// Add an inhibitor arc
    /// </summary>
    public WorkflowBuilder AddInhibitorArc(string sourceId, string targetId, int threshold = 0)
    {
        var arc = _net.AddArc<InhibitorArc>(sourceId, targetId);
        arc.InhibitorThreshold = threshold;
        return this;
    }

    /// <summary>
    /// Add a read arc (doesn't consume tokens)
    /// </summary>
    public WorkflowBuilder AddReadArc(string sourceId, string targetId, bool createCopy = false)
    {
        var arc = _net.AddArc<ReadArc>(sourceId, targetId);
        arc.CreateCopy = createCopy;
        return this;
    }

    /// <summary>
    /// Add a reset arc: when the target transition fires, the source place is fully
    /// drained (all tokens, including none). The reset arc never gates enabling — the
    /// transition still needs at least one normal or read input arc as its trigger.
    /// Set <paramref name="preserveTokenData"/> to carry the drained tokens' data into
    /// the firing transition (for compensation/audit); otherwise the tokens are discarded.
    /// </summary>
    public WorkflowBuilder AddResetArc(string sourceId, string targetId, bool preserveTokenData = false)
    {
        var arc = _net.AddArc<ResetArc>(sourceId, targetId);
        arc.PreserveTokenData = preserveTokenData;
        return this;
    }

    /// <summary>
    /// Connect a place to a transition with a normal arc
    /// </summary>
    public WorkflowBuilder Connect(string sourceId, string targetId)
    {
        return AddArc(sourceId, targetId);
    }

    /// <summary>
    /// Build and return the completed WorkflowNet
    /// </summary>
    public WorkflowNet Build()
    {
        return _net;
    }

    /// <summary>
    /// Validate and build the WorkflowNet
    /// </summary>
    public WorkflowNet BuildAndValidate()
    {
        var result = _net.ValidateWorkflowNet();
        if (!result.IsValid)
        {
            throw new InvalidOperationException(
                $"WorkflowNet validation failed: {string.Join(", ", result.Issues)}");
        }
        return _net;
    }
}
