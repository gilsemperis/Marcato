using System;
using System.Collections.Generic;
using System.Linq;
using VibeWorkflow.PetriNet;

namespace VibeWorkflow.WorkflowNet;

/// <summary>
/// Activity-focused fluent builder for constructing WorkflowNets
/// Hides Petri net complexity, focuses on business processes
/// </summary>
public class ActivityWorkflowBuilder
{
    private readonly WorkflowNet _net;
    private Place? _currentOutput;
    private Place? _sourcePlace;
    private Activity? _customStartActivity;
    private Activity? _customEndActivity;
    private int _placeCounter;
    private int _transitionCounter;

    public ActivityWorkflowBuilder(string name)
    {
        _net = new WorkflowNet { Name = name };
        // Automatically create source place
        _sourcePlace = _net.AddPlace<SourcePlace>("start", initialTokens: 0);
        _currentOutput = _sourcePlace;
    }

    /// <summary>
    /// Specify a custom activity to execute at workflow start
    /// If not specified, Build() will create a default StartActivity
    /// </summary>
    public ActivityWorkflowBuilder WithStartActivity(Activity activity)
    {
        _customStartActivity = activity;
        return this;
    }

    /// <summary>
    /// Specify a custom activity to execute at workflow end
    /// If not specified, Build() will create a default EndActivity
    /// </summary>
    public ActivityWorkflowBuilder WithEndActivity(Activity activity)
    {
        _customEndActivity = activity;
        return this;
    }

    /// <summary>
    /// Start the workflow with a source place
    /// Optional: source place is created automatically in the constructor
    /// </summary>
    public ActivityWorkflowBuilder Start()
    {
        // No-op: source place already created in constructor
        return this;
    }

    /// <summary>
    /// Add a sequential activity
    /// </summary>
    public ActivityWorkflowBuilder Activity(Activity activity)
    {
        if (_currentOutput == null)
            throw new InvalidOperationException("Must call Start() first");

        var transId = activity.Id;
        if (_net.Transitions.Any(t => t.Id == transId))
        {
            transId = $"{activity.Id}_{_transitionCounter++}";
        }

        var transition = _net.AddTransition<AutomaticTransition>(transId);
        _net.AddArc<NormalArc>(_currentOutput, transition);

        var nextPlace = _net.AddPlace<NormalPlace>(GeneratePlaceId(), 0);
        _net.AddArc<NormalArc>(transition, nextPlace);

        // Register the activity instance for this specific transition
        _net.RegisterTransitionActivity(transId, activity);

        _currentOutput = nextPlace;
        return this;
    }

    /// <summary>
    /// Add a manual/user activity
    /// </summary>
    public ActivityWorkflowBuilder ManualActivity(Activity activity, string requiredRole = "user")
    {
        if (_currentOutput == null)
            throw new InvalidOperationException("Must call Start() first");

        var transId = $"{activity.Id}_manual";
        var transition = _net.AddTransition<ManualTransition>(transId);
        transition.RequiredRole = requiredRole;
        _net.AddArc<NormalArc>(_currentOutput, transition);

        var nextPlace = _net.AddPlace<NormalPlace>(GeneratePlaceId(), 0);
        _net.AddArc<NormalArc>(transition, nextPlace);

        // Register the activity instance for this specific transition
        _net.RegisterTransitionActivity(transId, activity);

        _currentOutput = nextPlace;
        return this;
    }

    /// <summary>
    /// Add a message/event-driven activity
    /// </summary>
    public ActivityWorkflowBuilder MessageActivity(Activity activity, string messageType, string correlationKey)
    {
        if (_currentOutput == null)
            throw new InvalidOperationException("Must call Start() first");

        var transId = $"{activity.Id}_message";
        var transition = _net.AddTransition<MessageTransition>(transId);
        transition.MessageType = messageType;
        transition.CorrelationKey = correlationKey;
        _net.AddArc<NormalArc>(_currentOutput, transition);

        var nextPlace = _net.AddPlace<NormalPlace>(GeneratePlaceId(), 0);
        _net.AddArc<NormalArc>(transition, nextPlace);

        // Register the activity instance for this specific transition
        _net.RegisterTransitionActivity(transId, activity);

        _currentOutput = nextPlace;
        return this;
    }

    /// <summary>
    /// Add a timed/delayed activity
    /// </summary>
    public ActivityWorkflowBuilder TimedActivity(Activity activity, TimeSpan delay)
    {
        if (_currentOutput == null)
            throw new InvalidOperationException("Must call Start() first");

        var transId = $"{activity.Id}_timed";
        var transition = _net.AddTransition<TimedTransition>(transId);
        transition.Delay = delay;
        _net.AddArc<NormalArc>(_currentOutput, transition);

        var nextPlace = _net.AddPlace<NormalPlace>(GeneratePlaceId(), 0);
        _net.AddArc<NormalArc>(transition, nextPlace);

        // Register the activity instance for this specific transition
        _net.RegisterTransitionActivity(transId, activity);

        _currentOutput = nextPlace;
        return this;
    }

    /// <summary>
    /// Conditional branch - if/then/else
    /// </summary>
    public ActivityWorkflowBuilder Decision(string decisionId, Action<DecisionBuilder> configure)
    {
        if (_currentOutput == null)
            throw new InvalidOperationException("Must call Start() first");

        var decisionBuilder = new DecisionBuilder(this, _currentOutput, decisionId);
        configure(decisionBuilder);
        _currentOutput = decisionBuilder.Join();

        return this;
    }

    /// <summary>
    /// Parallel fork - multiple branches executing simultaneously
    /// </summary>
    public ActivityWorkflowBuilder Fork(Action<ForkBuilder> configure)
    {
        if (_currentOutput == null)
            throw new InvalidOperationException("Must call Start() first");

        var forkBuilder = new ForkBuilder(this, _currentOutput);
        configure(forkBuilder);
        _currentOutput = forkBuilder.Join();

        return this;
    }

    /// <summary>
    /// While loop - repeat body while condition is true
    /// </summary>
    public ActivityWorkflowBuilder Repeat(string repeatId, Action<RepeatBuilder> configure)
    {
        if (_currentOutput == null)
            throw new InvalidOperationException("Must call Start() first");

        var repeatBuilder = new RepeatBuilder(this, _currentOutput, repeatId);
        configure(repeatBuilder);
        _currentOutput = repeatBuilder.Join();

        return this;
    }

    /// <summary>
    /// Iterate - while loop with condition-driven body execution
    /// Alternative to Repeat with simpler structure
    /// </summary>
    public ActivityWorkflowBuilder Iterate(string iterateId, Action<IterateBuilder> configure)
    {
        if (_currentOutput == null)
            throw new InvalidOperationException("Must call Start() first");

        var iterateBuilder = new IterateBuilder(this, _currentOutput, iterateId);
        configure(iterateBuilder);
        _currentOutput = iterateBuilder.Exit();

        return this;
    }

    /// <summary>
    /// End the workflow with a sink place
    /// Optional: sink place is created automatically by Build() if needed
    /// </summary>
    public ActivityWorkflowBuilder End()
    {
        if (_currentOutput == null)
            throw new InvalidOperationException("Must call Start() first");

        var endActivity = new EndActivity($"end_{GenerateTransitionId()}");
        var endTransition = _net.AddTransition<AutomaticTransition>(endActivity.Id);
        _net.RegisterTransitionActivity(endActivity.Id, endActivity);
        _net.AddArc<NormalArc>(_currentOutput, endTransition);

        var sinkId = GetUniquePlaceId("end");
        var sink = _net.AddPlace<SinkPlace>(sinkId);
        _net.AddArc<NormalArc>(endTransition, sink);
        _currentOutput = sink;

        return this;
    }



    /// <summary>
    /// Build and return the completed WorkflowNet
    /// Automatically adds Start and End activities if not explicitly set
    /// </summary>
    public WorkflowNet Build()
    {
        if (_currentOutput == null)
            throw new InvalidOperationException("Workflow not properly initialized");

        // Check if we already have sink place (End() was called explicitly)
        var hasSinkPlace = _net.Places.OfType<SinkPlace>().Any();
        
        if (!hasSinkPlace)
        {
            // Add custom or default end activity
            var endActivity = _customEndActivity ?? new EndActivity($"end_{GenerateTransitionId()}");
            var endTransition = _net.AddTransition<AutomaticTransition>(endActivity.Id);
            _net.RegisterTransitionActivity(endActivity.Id, endActivity);
            _net.AddArc<NormalArc>(_currentOutput, endTransition);

            var sinkId = GetUniquePlaceId("end");
            var sink = _net.AddPlace<SinkPlace>(sinkId);
            _net.AddArc<NormalArc>(endTransition, sink);
        }

        return _net;
    }

    /// <summary>
    /// Build and validate the WorkflowNet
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

    /// <summary>
    /// Internal: Get current output place
    /// </summary>
    internal Place GetCurrentOutput() => _currentOutput ?? throw new InvalidOperationException("No current output");

    /// <summary>
    /// Internal: Set current output place
    /// </summary>
    internal void SetCurrentOutput(Place place) => _currentOutput = place;

    /// <summary>
    /// Internal: Add arc to Petri net
    /// </summary>
    internal void AddArc<TArc>(Node source, Node target) where TArc : Arc, new()
    {
        _net.AddArc<TArc>(source, target);
    }

    /// <summary>
    /// Internal: Add arc with guard
    /// </summary>
    internal void AddArcWithGuard(Place source, Transition target, Func<IDictionary<string, object>, bool> guard)
    {
        var arc = _net.AddArc<NormalArc>(source, target);
        arc.Guard = guard;
    }

    /// <summary>
    /// Internal: Add arc with guard (any node-to-node, must be Place->Transition or Transition->Place)
    /// </summary>
    internal void AddArcWithGuard(Node source, Node target, Func<IDictionary<string, object>, bool> guard)
    {
        var arc = _net.AddArc<NormalArc>(source, target);
        arc.Guard = guard;
    }

    /// <summary>
    /// Internal: Add place
    /// </summary>
    internal Place AddPlace(string id)
    {
        return _net.AddPlace<NormalPlace>(id);
    }

    /// <summary>
    /// Internal: Add transition
    /// </summary>
    internal Transition AddTransition(string id)
    {
        return _net.AddTransition<AutomaticTransition>(id);
    }

    /// <summary>
    /// Internal: Register an activity for a transition
    /// </summary>
    internal void RegisterTransitionActivity(string transitionId, Activity activity)
    {
        _net.RegisterTransitionActivity(transitionId, activity);
    }

    private string GeneratePlaceId() => $"p{_placeCounter++}";
    private string GenerateTransitionId() => $"t{_transitionCounter++}";

    private string GetUniquePlaceId(string baseId)
    {
        if (!_net.Places.Any(p => p.Id == baseId))
        {
            return baseId;
        }

        var counter = 1;
        var candidate = $"{baseId}_{counter}";
        while (_net.Places.Any(p => p.Id == candidate))
        {
            counter++;
            candidate = $"{baseId}_{counter}";
        }

        return candidate;
    }
}

/// <summary>
/// Builder for decision (if/then/else) branches
/// </summary>
public class DecisionBuilder
{
    private readonly ActivityWorkflowBuilder _parent;
    private readonly Place _input;
    private readonly string _decisionId;
    private readonly Transition _decisionTransition;
    private readonly XorSplitActivity _splitActivity;
    private readonly List<(Func<IDictionary<string, object>, bool> Condition, BranchBuilder Branch, Place Start)> _branches = new();
    private BranchBuilder? _elseBranch;
    private Place? _elseStart;

    public DecisionBuilder(ActivityWorkflowBuilder parent, Place input, string decisionId)
    {
        _parent = parent;
        _input = input;
        _decisionId = decisionId;
        
        // Create XOR-split routing activity
        _splitActivity = new XorSplitActivity(_decisionId + "_split");
        _decisionTransition = _parent.AddTransition(_splitActivity.Id);
        _parent.RegisterTransitionActivity(_splitActivity.Id, _splitActivity);
        _parent.AddArc<NormalArc>(_input, _decisionTransition);
    }

    /// <summary>
    /// Add a then/when branch with condition
    /// </summary>
    public DecisionBuilder Then(Func<IDictionary<string, object>, bool> condition, Action<BranchBuilder> configure)
    {
        var branchStart = _parent.AddPlace(_decisionId + "_branch_" + _branches.Count);
        _parent.AddArcWithGuard(_decisionTransition, branchStart, condition);

        var branch = new BranchBuilder(_parent, branchStart);
        configure(branch);
        _branches.Add((condition, branch, branchStart));
        return this;
    }

    /// <summary>
    /// Add an else branch (fallback)
    /// </summary>
    public DecisionBuilder Else(Action<BranchBuilder> configure)
    {
        _elseStart = _parent.AddPlace(_decisionId + "_else");
        _elseBranch = new BranchBuilder(_parent, _elseStart);
        configure(_elseBranch);
        return this;
    }

    /// <summary>
    /// Create join point and return output
    /// </summary>
    internal Place Join()
    {
        var joinId = _decisionId + "_join";
        var joinActivity = new XorJoinActivity(joinId);
        var joinTransition = _parent.AddTransition(joinId);
        _parent.RegisterTransitionActivity(joinId, joinActivity);
        
        var joinPlace = _parent.AddPlace(joinId + "_p");
        _parent.AddArc<NormalArc>(joinTransition, joinPlace);

        foreach (var (_, branch, _) in _branches)
        {
            var branchOutput = branch.GetOutput();
            _parent.AddArc<NormalArc>(branchOutput, joinTransition);
        }

        if (_elseBranch != null && _elseStart != null)
        {
            var elseGuard = new Func<IDictionary<string, object>, bool>(ctx =>
                !_branches.Any(b => b.Condition(ctx)));
            _parent.AddArcWithGuard(_decisionTransition, _elseStart, elseGuard);

            var elseOutput = _elseBranch.GetOutput();
            _parent.AddArc<NormalArc>(elseOutput, joinTransition);
        }

        return joinPlace;
    }
}

/// <summary>
/// Builder for fork (parallel execution) branches
/// </summary>
public class ForkBuilder
{
    private readonly ActivityWorkflowBuilder _parent;
    private readonly Place _input;
    private readonly Transition _forkTransition;
    private readonly AndSplitActivity _forkActivity;
    private readonly List<BranchBuilder> _branches = new();
    private readonly string _forkId;

    public ForkBuilder(ActivityWorkflowBuilder parent, Place input)
    {
        _parent = parent;
        _input = input;
        _forkId = "fork_" + Guid.NewGuid().ToString("N").Substring(0, 8);
        
        // Create AND-split routing activity
        _forkActivity = new AndSplitActivity(_forkId);
        _forkTransition = _parent.AddTransition(_forkId);
        _parent.RegisterTransitionActivity(_forkId, _forkActivity);
        _parent.AddArc<NormalArc>(_input, _forkTransition);
    }

    /// <summary>
    /// Add a parallel branch
    /// </summary>
    public ForkBuilder Branch(Action<BranchBuilder> configure)
    {
        var branchStart = _parent.AddPlace(_forkId + "_branch_" + _branches.Count);
        _parent.AddArc<NormalArc>(_forkTransition, branchStart);

        var branch = new BranchBuilder(_parent, branchStart);
        configure(branch);
        _branches.Add(branch);
        return this;
    }

    /// <summary>
    /// Create join point and return output
    /// </summary>
    internal Place Join()
    {
        var joinId = _forkId + "_join";
        var joinActivity = new AndJoinActivity(joinId);
        var joinTransition = _parent.AddTransition(joinId);
        _parent.RegisterTransitionActivity(joinId, joinActivity);
        
        var joinPlace = _parent.AddPlace(joinId + "_p");
        _parent.AddArc<NormalArc>(joinTransition, joinPlace);

        foreach (var branch in _branches)
        {
            var branchOutput = branch.GetOutput();
            _parent.AddArc<NormalArc>(branchOutput, joinTransition);
        }

        return joinPlace;
    }
}

/// <summary>
/// Builder for a single branch (used in decisions and forks)
/// </summary>
public class BranchBuilder
{
    private readonly ActivityWorkflowBuilder _parent;
    private Place _output;

    public BranchBuilder(ActivityWorkflowBuilder parent, Place startPlace)
    {
        _parent = parent;
        _output = startPlace;
    }

    /// <summary>
    /// Add activity to this branch
    /// </summary>
    public BranchBuilder Activity(Activity activity)
    {
        return WithBranchContext(() => _parent.Activity(activity));
    }

    /// <summary>
    /// Add a manual/user activity to this branch
    /// </summary>
    public BranchBuilder ManualActivity(Activity activity, string requiredRole = "user")
    {
        return WithBranchContext(() => _parent.ManualActivity(activity, requiredRole));
    }

    /// <summary>
    /// Add a message/event-driven activity to this branch
    /// </summary>
    public BranchBuilder MessageActivity(Activity activity, string messageType, string correlationKey)
    {
        return WithBranchContext(() => _parent.MessageActivity(activity, messageType, correlationKey));
    }

    /// <summary>
    /// Add a timed/delayed activity to this branch
    /// </summary>
    public BranchBuilder TimedActivity(Activity activity, TimeSpan delay)
    {
        return WithBranchContext(() => _parent.TimedActivity(activity, delay));
    }

    /// <summary>
    /// Add a conditional decision within this branch
    /// </summary>
    public BranchBuilder Decision(string decisionId, Action<DecisionBuilder> configure)
    {
        return WithBranchContext(() => _parent.Decision(decisionId, configure));
    }

    /// <summary>
    /// Add a parallel fork within this branch
    /// </summary>
    public BranchBuilder Fork(Action<ForkBuilder> configure)
    {
        return WithBranchContext(() => _parent.Fork(configure));
    }

    /// <summary>
    /// Add a while loop within this branch
    /// </summary>
    public BranchBuilder Repeat(string repeatId, Action<RepeatBuilder> configure)
    {
        return WithBranchContext(() => _parent.Repeat(repeatId, configure));
    }

    /// <summary>
    /// Add an iterate loop within this branch
    /// </summary>
    public BranchBuilder Iterate(string iterateId, Action<IterateBuilder> configure)
    {
        return WithBranchContext(() => _parent.Iterate(iterateId, configure));
    }

    private BranchBuilder WithBranchContext(Action action)
    {
        var oldOutput = _parent.GetCurrentOutput();
        _parent.SetCurrentOutput(_output);
        action();
        _output = _parent.GetCurrentOutput();
        _parent.SetCurrentOutput(oldOutput);
        return this;
    }

    /// <summary>
    /// Get the output place of this branch
    /// </summary>
    internal Place GetOutput() => _output;
}

/// <summary>
/// Builder for while loop (repeat) construct
/// </summary>
public class RepeatBuilder
{
    private readonly ActivityWorkflowBuilder _parent;
    private readonly Place _input;
    private readonly string _repeatId;
    private readonly Transition _loopTransition;
    private readonly WhileLoopActivity _loopActivity;
    private readonly Place _loopEntryPlace; // OR-join point for initial entry and loop-back
    private Func<IDictionary<string, object>, bool> _condition = _ => true;
    private BranchBuilder? _body;
    private Place? _bodyStart;

    public RepeatBuilder(ActivityWorkflowBuilder parent, Place input, string repeatId)
    {
        _parent = parent;
        _input = input;
        _repeatId = repeatId;

        // Create OR-join place: accepts tokens from EITHER initial entry OR loop-back
        // This implements the implicit OR-join pattern from van der Aalst (place with multiple incoming arcs)
        _loopEntryPlace = _parent.AddPlace(_repeatId + "_entry");
        
        // Create pass-through transition for initial entry (Place→Transition→Place)
        var passthroughActivity = new PassthroughActivity(_repeatId + "_init");
        var initialTransition = _parent.AddTransition(_repeatId + "_init");
        _parent.RegisterTransitionActivity(_repeatId + "_init", passthroughActivity);
        _parent.AddArc<NormalArc>(_input, initialTransition);
        _parent.AddArc<NormalArc>(initialTransition, _loopEntryPlace);

        // Create XOR-split routing activity for condition evaluation
        _loopActivity = new WhileLoopActivity(_repeatId + "_loop");
        _loopTransition = _parent.AddTransition(_loopActivity.Id);
        _parent.RegisterTransitionActivity(_loopActivity.Id, _loopActivity);
        _parent.AddArc<NormalArc>(_loopEntryPlace, _loopTransition);
    }

    /// <summary>
    /// Define the loop condition and body
    /// </summary>
    public RepeatBuilder While(Func<IDictionary<string, object>, bool> condition, Action<BranchBuilder> configureBody)
    {
        _condition = condition ?? (_ => true);

        // Create entry to loop body
        _bodyStart = _parent.AddPlace(_repeatId + "_body");
        _parent.AddArcWithGuard(_loopTransition, _bodyStart, _condition);

        // Configure loop body
        _body = new BranchBuilder(_parent, _bodyStart);
        configureBody(_body);

        return this;
    }

    /// <summary>
    /// Create loop structure and return output place
    /// </summary>
    internal Place Join()
    {
        if (_body == null || _bodyStart == null)
            throw new InvalidOperationException("While() must be called before Join()");

        // Create exit path (when condition is false)
        var exitPlace = _parent.AddPlace(_repeatId + "_exit");
        var negatedCondition = new Func<IDictionary<string, object>, bool>(ctx => !_condition(ctx));
        _parent.AddArcWithGuard(_loopTransition, exitPlace, negatedCondition);

        // Create loop-back path from body output to OR-join entry place
        // Uses a pass-through transition to maintain Place→Transition→Place pattern
        var bodyOutput = _body.GetOutput();
        var loopBackActivity = new PassthroughActivity(_repeatId + "_loopback");
        var loopBackTransition = _parent.AddTransition(_repeatId + "_loopback");
        _parent.RegisterTransitionActivity(_repeatId + "_loopback", loopBackActivity);
        _parent.AddArc<NormalArc>(bodyOutput, loopBackTransition);
        _parent.AddArc<NormalArc>(loopBackTransition, _loopEntryPlace);

        return exitPlace;
    }
}
