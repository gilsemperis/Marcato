using System;
using System.Collections.Generic;
using VibeWorkflow.PetriNet;

namespace VibeWorkflow.WorkflowNet;

/// <summary>
/// Builder for while-loop iteration constructs
/// Executes loop body zero or more times while condition is true
/// </summary>
public class IterateBuilder
{
    private readonly ActivityWorkflowBuilder _parent;
    private readonly string _iterateId;
    private readonly Place _loopEntryPlace;
    private readonly Transition _conditionTransition;
    private Func<IDictionary<string, object>, bool>? _condition;
    private BranchBuilder? _body;

    public IterateBuilder(ActivityWorkflowBuilder parent, Place loopInput, string iterateId)
    {
        _parent = parent;
        _iterateId = iterateId;
        
        // Create OR-join place: accepts tokens from EITHER initial entry OR loop-back
        _loopEntryPlace = _parent.AddPlace(_iterateId + "_entry");
        
        // Create pass-through transition for initial entry (connect input to loop entry)
        var passthroughActivity = new PassthroughActivity(_iterateId + "_init");
        var initialTransition = _parent.AddTransition(_iterateId + "_init");
        _parent.RegisterTransitionActivity(_iterateId + "_init", passthroughActivity);
        _parent.AddArc<NormalArc>(loopInput, initialTransition);
        _parent.AddArc<NormalArc>(initialTransition, _loopEntryPlace);
        
        // Create condition evaluation transition
        var conditionActivity = new IterateConditionActivity(_iterateId + "_condition");
        _conditionTransition = _parent.AddTransition(_iterateId + "_condition");
        _parent.RegisterTransitionActivity(_conditionTransition.Id, conditionActivity);
        _parent.AddArc<NormalArc>(_loopEntryPlace, _conditionTransition);
    }

    /// <summary>
    /// Define the loop condition and body
    /// Evaluates condition at loop entry; if true, executes body and loops back
    /// If false, exits the loop
    /// </summary>
    public IterateBuilder While(
        Func<IDictionary<string, object>, bool> condition,
        Action<BranchBuilder> bodyConfig)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(bodyConfig);

        _condition = condition;
        
        // Setup loop body
        var bodyStart = _parent.AddPlace(_iterateId + "_body");
        _parent.AddArcWithGuard(_conditionTransition, bodyStart, _condition);
        
        var bodyBranch = new BranchBuilder(_parent, bodyStart);
        bodyConfig(bodyBranch);
        _body = bodyBranch;
        
        // Create loopback transition to route body output back to loop entry
        var loopBackTransition = _parent.AddTransition(_iterateId + "_loopback");
        var loopBackActivity = new PassthroughActivity(_iterateId + "_loopback");
        _parent.RegisterTransitionActivity(loopBackTransition.Id, loopBackActivity);
        
        var bodyOutput = _body.GetOutput();
        _parent.AddArc<NormalArc>(bodyOutput, loopBackTransition);
        _parent.AddArc<NormalArc>(loopBackTransition, _loopEntryPlace);
        
        return this;
    }

    /// <summary>
    /// Create exit point when condition evaluates to false
    /// Called by ActivityWorkflowBuilder after While() is configured
    /// </summary>
    internal Place Exit()
    {
        if (_condition == null)
            throw new InvalidOperationException("Must call While() before Exit()");

        var exitPlace = _parent.AddPlace(_iterateId + "_exit");
        
        // Guard to exit when condition is FALSE (negation)
        var exitGuard = new Func<IDictionary<string, object>, bool>(ctx => !_condition(ctx));
        _parent.AddArcWithGuard(_conditionTransition, exitPlace, exitGuard);
        
        return exitPlace;
    }
}
