using System;
using System.Collections.Generic;
using System.Linq;
using Marcato.PetriNet;

namespace Marcato.WorkflowNet;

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

    // Tracks AND-split (Fork) nesting. A recovery point must be a sequential cut — at its entry
    // the only live token is the one entering it — so it cannot be authored inside a Fork branch.
    private int _concurrencyDepth;

    // When set, an activity's transition id is its (caller-guaranteed unique) Activity.Id verbatim,
    // with no random GUID suffix. The serialization loader turns this on so transition ids derive
    // deterministically from the definition's step names — required for event-log/snapshot
    // correlation to survive a reload of the same definition.
    private bool _stableTransitionIds;

    public ActivityWorkflowBuilder(string name)
    {
        _net = new WorkflowNet { Name = name };
        // Automatically create source place
        _sourcePlace = _net.AddPlace<SourcePlace>("start");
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
    /// Derive transition ids directly from each activity's <see cref="Activity.Id"/> instead of
    /// appending a random GUID suffix. The caller must guarantee ids are unique across the
    /// workflow (the serialization loader enforces this via globally-unique step names). Enables
    /// a serialized definition to round-trip to the same net, so event logs and snapshots keyed
    /// by transition id stay valid across reloads.
    /// </summary>
    public ActivityWorkflowBuilder WithStableTransitionIds()
    {
        _stableTransitionIds = true;
        return this;
    }

    // Transition id for a user-facing activity step: verbatim id in stable mode, else GUID-suffixed.
    private string MakeTransitionId(Activity activity, string kindInfix)
        => _stableTransitionIds
            ? activity.Id
            : $"{activity.Id}_{kindInfix}{Guid.NewGuid().ToString("N")[..8]}";

    // Base id for a synthetic construct (Fork/ReceiveOrTimeout/RecoveryPoint/SubWorkflow). In stable
    // mode the caller-supplied id is used verbatim — the caller guarantees uniqueness (the
    // serialization loader does so via globally-unique step ids) — so the net round-trips to the
    // same transition ids. Otherwise a GUID suffix keeps repeated fluent builds from colliding.
    private string StableOr(string id)
        => _stableTransitionIds ? id : $"{id}_{Guid.NewGuid().ToString("N")[..8]}";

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
    public ActivityWorkflowBuilder Activity(Activity activity) => AddActivityStep(activity, null);

    /// <summary>
    /// Add a sequential activity with a per-step execution timeout. If the activity runs longer than
    /// <paramref name="timeout"/> the engine cancels it (via <see cref="IActivityContext.CancellationToken"/>)
    /// and fails the step.
    /// </summary>
    public ActivityWorkflowBuilder Activity(Activity activity, TimeSpan timeout) => AddActivityStep(activity, timeout);

    private ActivityWorkflowBuilder AddActivityStep(Activity activity, TimeSpan? timeout)
    {
        if (_currentOutput == null)
            throw new InvalidOperationException("Must call Start() first");

        var transId = MakeTransitionId(activity, "");

        var transition = _net.AddTransition<AutomaticTransition>(transId);
        _net.AddArc<NormalArc>(_currentOutput, transition);

        var nextPlace = _net.AddPlace<NormalPlace>(GeneratePlaceId());
        _net.AddArc<NormalArc>(transition, nextPlace);

        // Register the activity instance for this specific transition
        _net.RegisterTransitionActivity(transId, activity);
        if (timeout is { } t) _net.RegisterTransitionTimeout(transId, t);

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

        var transId = MakeTransitionId(activity, "manual_");
        var transition = _net.AddTransition<ManualTransition>(transId);
        transition.RequiredRole = requiredRole;
        _net.AddArc<NormalArc>(_currentOutput, transition);

        var nextPlace = _net.AddPlace<NormalPlace>(GeneratePlaceId());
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

        var transId = MakeTransitionId(activity, "message_");
        var transition = _net.AddTransition<MessageTransition>(transId);
        transition.MessageType = messageType;
        transition.CorrelationKey = correlationKey;
        _net.AddArc<NormalArc>(_currentOutput, transition);

        var nextPlace = _net.AddPlace<NormalPlace>(GeneratePlaceId());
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

        var transId = MakeTransitionId(activity, "timed_");
        var transition = _net.AddTransition<TimedTransition>(transId);
        transition.Delay = delay;
        _net.AddArc<NormalArc>(_currentOutput, transition);

        var nextPlace = _net.AddPlace<NormalPlace>(GeneratePlaceId());
        _net.AddArc<NormalArc>(transition, nextPlace);

        // Register the activity instance for this specific transition
        _net.RegisterTransitionActivity(transId, activity);

        _currentOutput = nextPlace;
        return this;
    }

    /// <summary>
    /// Wait for a correlated message OR a timeout, whichever comes first — a race between a
    /// message wait and a timed wait sharing one entry place (an XOR split/join). On the reply,
    /// <paramref name="onReply"/> runs; if <paramref name="timeout"/> elapses first,
    /// <paramref name="onTimeout"/> runs. Both branches rejoin and execution continues.
    ///
    /// The reply payload delivered to <c>engine.Resume</c> is folded onto the token entering the
    /// reply branch; an external scheduler fires the timeout via <c>engine.ExpireWait</c>.
    /// </summary>
    /// <param name="messageType">Message type the reply is delivered under.</param>
    /// <param name="correlationKey">Token-data field holding this instance's correlation value.</param>
    /// <param name="onReply">Builds the branch taken when the message arrives.</param>
    /// <param name="timeout">How long to wait before taking the timeout branch.</param>
    /// <param name="onTimeout">Builds the branch taken when the timeout elapses.</param>
    public ActivityWorkflowBuilder ReceiveOrTimeout(
        string messageType,
        string correlationKey,
        Action<BranchBuilder> onReply,
        TimeSpan timeout,
        Action<BranchBuilder> onTimeout)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        return BuildReceiveOrTimeout(
            $"receive_{messageType}_{suffix}", $"timeout_{suffix}",
            messageType, correlationKey, onReply, timeout, onTimeout);
    }

    /// <summary>
    /// <see cref="ReceiveOrTimeout(string,string,Action{BranchBuilder},TimeSpan,Action{BranchBuilder})"/>
    /// with a caller-supplied <paramref name="id"/> seeding the synthetic transition ids, so a
    /// serialized definition round-trips to the same net (stable ids for the event log / snapshots).
    /// </summary>
    public ActivityWorkflowBuilder ReceiveOrTimeout(
        string id,
        string messageType,
        string correlationKey,
        Action<BranchBuilder> onReply,
        TimeSpan timeout,
        Action<BranchBuilder> onTimeout)
    {
        var baseId = StableOr(id);
        return BuildReceiveOrTimeout(
            $"{baseId}_receive", $"{baseId}_timeout",
            messageType, correlationKey, onReply, timeout, onTimeout);
    }

    private ActivityWorkflowBuilder BuildReceiveOrTimeout(
        string msgId, string timedId,
        string messageType, string correlationKey,
        Action<BranchBuilder> onReply, TimeSpan timeout, Action<BranchBuilder> onTimeout)
    {
        if (_currentOutput == null)
            throw new InvalidOperationException("Must call Start() first");

        var input = _currentOutput;

        // Reply gate: a MessageTransition out of the shared entry place. The gate itself just
        // passes the token through (with the delivered payload folded in by the engine); the
        // reply work lives in the onReply branch.
        var msgTransition = _net.AddTransition<MessageTransition>(msgId);
        msgTransition.MessageType = messageType;
        msgTransition.CorrelationKey = correlationKey;
        _net.RegisterTransitionActivity(msgId, new PassthroughActivity(msgId));
        _net.AddArc<NormalArc>(input, msgTransition);
        var replyStart = _net.AddPlace<NormalPlace>(GeneratePlaceId());
        _net.AddArc<NormalArc>(msgTransition, replyStart);

        // Timeout gate: a TimedTransition out of the same place (free-choice XOR with the reply).
        var timedTransition = _net.AddTransition<TimedTransition>(timedId);
        timedTransition.Delay = timeout;
        _net.RegisterTransitionActivity(timedId, new PassthroughActivity(timedId));
        _net.AddArc<NormalArc>(input, timedTransition);
        var timeoutStart = _net.AddPlace<NormalPlace>(GeneratePlaceId());
        _net.AddArc<NormalArc>(timedTransition, timeoutStart);

        // Build the two branches.
        var replyBranch = new BranchBuilder(this, replyStart);
        onReply(replyBranch);
        var timeoutBranch = new BranchBuilder(this, timeoutStart);
        onTimeout(timeoutBranch);

        // XOR-join the branch outputs into a single continuation place.
        var joinPlace = _net.AddPlace<NormalPlace>(GeneratePlaceId());
        MergeIntoJoin(replyBranch.GetOutput(), joinPlace, $"{msgId}_merge");
        MergeIntoJoin(timeoutBranch.GetOutput(), joinPlace, $"{timedId}_merge");

        _currentOutput = joinPlace;
        return this;
    }

    private void MergeIntoJoin(Place branchOutput, Place joinPlace, string mergeId)
    {
        var merge = _net.AddTransition<AutomaticTransition>(mergeId);
        _net.RegisterTransitionActivity(mergeId, new XorJoinActivity(mergeId));
        _net.AddArc<NormalArc>(branchOutput, merge);
        _net.AddArc<NormalArc>(merge, joinPlace);
    }

    /// <summary>
    /// Add a sub-workflow step. The child workflow runs synchronously to completion;
    /// its output token data flows into the next step of this workflow.
    /// </summary>
    public ActivityWorkflowBuilder SubWorkflow(WorkflowNet childWorkflow, WorkflowEngine engine)
    {
        var activity = new SubWorkflowActivity(childWorkflow, engine);
        return BuildSubWorkflow($"{activity.Id}_sub_{Guid.NewGuid().ToString("N")[..8]}", activity);
    }

    /// <summary>
    /// <see cref="SubWorkflow(WorkflowNet,WorkflowEngine)"/> with a caller-supplied
    /// <paramref name="id"/> seeding the transition id, so a serialized definition round-trips to
    /// the same net (stable id for the event log / snapshots).
    /// </summary>
    public ActivityWorkflowBuilder SubWorkflow(string id, WorkflowNet childWorkflow, WorkflowEngine engine)
        => BuildSubWorkflow(StableOr(id), new SubWorkflowActivity(childWorkflow, engine));

    private ActivityWorkflowBuilder BuildSubWorkflow(string transId, SubWorkflowActivity activity)
    {
        if (_currentOutput == null)
            throw new InvalidOperationException("Must call Start() first");

        var transition = _net.AddTransition<AutomaticTransition>(transId);
        _net.AddArc<NormalArc>(_currentOutput, transition);

        var nextPlace = _net.AddPlace<NormalPlace>(GeneratePlaceId());
        _net.AddArc<NormalArc>(transition, nextPlace);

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
        => ForkCore($"fork_{Guid.NewGuid().ToString("N")[..8]}", configure);

    /// <summary>
    /// <see cref="Fork(Action{ForkBuilder})"/> with a caller-supplied <paramref name="forkId"/>
    /// seeding the synthetic split/branch/join ids, so a serialized definition round-trips to the
    /// same net (stable ids for the event log / snapshots).
    /// </summary>
    public ActivityWorkflowBuilder Fork(string forkId, Action<ForkBuilder> configure)
        => ForkCore(StableOr(forkId), configure);

    private ActivityWorkflowBuilder ForkCore(string forkId, Action<ForkBuilder> configure)
    {
        if (_currentOutput == null)
            throw new InvalidOperationException("Must call Start() first");

        var forkBuilder = new ForkBuilder(this, _currentOutput, forkId);
        configure(forkBuilder);
        _currentOutput = forkBuilder.Join();

        return this;
    }

    /// <summary>
    /// Wrap a single-entry / single-exit fragment in a recovery point. On entry the engine
    /// snapshots the marking; on an unhandled failure inside the scope it compensates the
    /// in-scope effects, restores the marking, and (if <paramref name="maxRetries"/> allows)
    /// resumes the body, otherwise escalates to the enclosing scope or a total abort.
    ///
    /// Must be a sequential cut: a recovery point cannot be placed inside a Fork branch (a
    /// snapshot is global, so rolling one back would also roll back a concurrent sibling). The
    /// body itself may contain any sequential/Decision/Fork content and nested recovery points.
    /// </summary>
    /// <param name="scopeId">Identifier for this recovery scope, used in the bracket events.</param>
    /// <param name="configure">Builds the scope body over a single-token entry.</param>
    /// <param name="maxRetries">Rollback-and-resume attempts before escalating. 0 (default) =
    /// roll back then escalate immediately.</param>
    public ActivityWorkflowBuilder RecoveryPoint(string scopeId, Action<BranchBuilder> configure, int maxRetries = 0)
        => RecoveryPoint(scopeId, configure,
            maxRetries == 0 ? RecoveryPolicy.EscalateImmediately : RecoveryPolicy.Retry(maxRetries));

    /// <summary>
    /// Wrap a single-entry / single-exit fragment in a recovery point with an explicit resume
    /// <paramref name="policy"/> (retry count, backoff, retryable-failure predicate). See the other
    /// overload for the rollback/escalate semantics and the sequential-cut requirement.
    /// </summary>
    /// <param name="scopeId">Identifier for this recovery scope, used in the bracket events.</param>
    /// <param name="configure">Builds the scope body over a single-token entry.</param>
    /// <param name="policy">How a failure inside the scope is resumed or escalated.</param>
    public ActivityWorkflowBuilder RecoveryPoint(string scopeId, Action<BranchBuilder> configure, RecoveryPolicy policy)
    {
        if (_currentOutput == null)
            throw new InvalidOperationException("Must call Start() first");
        if (_concurrencyDepth > 0)
            throw new InvalidOperationException(
                $"RecoveryPoint '{scopeId}' must be a sequential cut and cannot be placed inside a " +
                "Fork branch; a snapshot is global, so rolling it back would also roll back a " +
                "concurrent sibling. Place the recovery point around the Fork, or inside a single branch's own scope.");
        if (policy == null)
            throw new ArgumentNullException(nameof(policy));

        // Stable in serialized mode (scopeId is caller-unique); GUID-suffixed for fluent reuse.
        var enterId = StableOr($"{scopeId}_rp_enter");
        var exitId = StableOr($"{scopeId}_rp_exit");

        // Entry marker transition: captures the rollback anchor when it fires.
        var enterActivity = new RecoveryPointEnterActivity(scopeId, enterId, policy);
        var enterTransition = _net.AddTransition<AutomaticTransition>(enterActivity.Id);
        _net.RegisterTransitionActivity(enterActivity.Id, enterActivity);
        _net.AddArc<NormalArc>(_currentOutput, enterTransition);

        var scopeStart = _net.AddPlace<NormalPlace>(GeneratePlaceId());
        _net.AddArc<NormalArc>(enterTransition, scopeStart);

        // Body: build over the scope-start place using the same branch-scoped builder as Fork/Decision.
        var scope = new BranchBuilder(this, scopeStart);
        configure(scope);
        var scopeEnd = scope.GetOutput();

        // Exit marker transition: pops the frame on a clean exit.
        var exitActivity = new RecoveryPointExitActivity(scopeId, exitId);
        var exitTransition = _net.AddTransition<AutomaticTransition>(exitActivity.Id);
        _net.RegisterTransitionActivity(exitActivity.Id, exitActivity);
        _net.AddArc<NormalArc>(scopeEnd, exitTransition);

        var scopeExit = _net.AddPlace<NormalPlace>(GeneratePlaceId());
        _net.AddArc<NormalArc>(exitTransition, scopeExit);

        _currentOutput = scopeExit;
        return this;
    }

    /// <summary>
    /// Repeat - while loop with condition-driven body execution
    /// </summary>
    public ActivityWorkflowBuilder Repeat(string repeatId, Action<RepeatBuilder> configure)
    {
        if (_currentOutput == null)
            throw new InvalidOperationException("Must call Start() first");

        var repeatBuilder = new RepeatBuilder(this, _currentOutput, repeatId);
        configure(repeatBuilder);
        _currentOutput = repeatBuilder.Exit();

        return this;
    }

    /// <summary>
    /// Wrap a single-entry / single-exit region in a <b>cancellation scope</b> (van der Aalst's
    /// Cancel Region, WCP-25 — see docs/CancellationDesign.md). While the region is active, a
    /// correlated cancel message can <b>drain every in-flight token in the region</b> (via reset arcs)
    /// and route forward to the <paramref name="onCancel"/> branch; the two paths XOR-join into a
    /// single continuation. If the region completes normally, the cancel can no longer fire and flow
    /// continues past the body.
    ///
    /// This is modeled cancellation — deterministic and part of the net — as opposed to the
    /// control-plane <see cref="WorkflowEngine.CancelAsync"/> (which terminates the whole instance).
    /// The cancel message is delivered like any other, via <see cref="WorkflowEngine.Resume"/>, so it
    /// takes effect while the region is <em>parked</em> (its body is waiting on a message/timer or
    /// otherwise has no eligible transition). Cancelling a purely-computing region that never parks is
    /// the job of the whole-instance control-plane Cancel, not this construct.
    /// </summary>
    /// <param name="scopeId">Identifier seeding the synthetic transition ids.</param>
    /// <param name="cancelMessageType">Message type that triggers cancellation of the region.</param>
    /// <param name="correlationKey">Token-data field holding this instance's correlation value.</param>
    /// <param name="body">Builds the cancellable region over a single-token entry.</param>
    /// <param name="onCancel">Builds the branch taken when the region is cancelled.</param>
    public ActivityWorkflowBuilder CancelScope(
        string scopeId,
        string cancelMessageType,
        string correlationKey,
        Action<BranchBuilder> body,
        Action<BranchBuilder> onCancel)
    {
        if (_currentOutput == null)
            throw new InvalidOperationException("Must call Start() first");

        var enterId  = StableOr($"{scopeId}_cs_enter");
        var exitId   = StableOr($"{scopeId}_cs_exit");
        var cancelId = StableOr($"{scopeId}_cs_cancel");

        // Enter: AND-split the incoming token into the body-entry place and a region-"active" control
        // place. The control token's presence means "the region is live"; it gates the cancel and is
        // consumed on a clean exit, so cancellation is impossible once the region has finished.
        var enter = _net.AddTransition<AutomaticTransition>(enterId);
        _net.RegisterTransitionActivity(enterId, new PassthroughActivity(enterId));
        _net.AddArc<NormalArc>(_currentOutput, enter);

        var bodyStart = _net.AddPlace<NormalPlace>(GeneratePlaceId());
        var active    = _net.AddPlace<NormalPlace>(GeneratePlaceId());
        _net.AddArc<NormalArc>(enter, bodyStart);
        _net.AddArc<NormalArc>(enter, active);

        // Build the region body; the places it creates (plus the entry place) are the interior the
        // cancel transition drains. Diff the net's place set around the body build to capture them.
        var before = new HashSet<Place>(_net.Places);
        var bodyScope = new BranchBuilder(this, bodyStart);
        body(bodyScope);
        var bodyEnd = bodyScope.GetOutput();

        var interior = _net.Places.Where(p => !before.Contains(p)).ToList();
        interior.Add(bodyStart);   // created before the snapshot, but it is interior to the region

        // Exit: AND-join the body output with the control token, consuming "active" so the cancel can
        // no longer fire. The control arc is added first so the body's (fresher) token data wins the
        // merge over the control token's entry-time copy.
        var exit = _net.AddTransition<AutomaticTransition>(exitId);
        _net.RegisterTransitionActivity(exitId, new PassthroughActivity(exitId));
        _net.AddArc<NormalArc>(active, exit);
        _net.AddArc<NormalArc>(bodyEnd, exit);
        var normalContinuation = _net.AddPlace<NormalPlace>(GeneratePlaceId());
        _net.AddArc<NormalArc>(exit, normalContinuation);

        // Cancel: a MessageTransition gated by the control token (so it can only fire while the region
        // is active), with a reset arc draining every interior place. On delivery it consumes the
        // control token, clears all in-flight region tokens, and routes to the onCancel branch.
        var cancel = _net.AddTransition<MessageTransition>(cancelId);
        cancel.MessageType = cancelMessageType;
        cancel.CorrelationKey = correlationKey;
        _net.RegisterTransitionActivity(cancelId, new PassthroughActivity(cancelId));
        _net.AddArc<NormalArc>(active, cancel);
        foreach (var p in interior)
            _net.AddArc<ResetArc>(p, cancel);
        var cancelStart = _net.AddPlace<NormalPlace>(GeneratePlaceId());
        _net.AddArc<NormalArc>(cancel, cancelStart);

        var cancelBranch = new BranchBuilder(this, cancelStart);
        onCancel(cancelBranch);
        var cancelEnd = cancelBranch.GetOutput();

        // XOR-join the normal and cancelled paths into one continuation.
        var joinPlace = _net.AddPlace<NormalPlace>(GeneratePlaceId());
        MergeIntoJoin(normalContinuation, joinPlace, $"{scopeId}_cs_merge_ok");
        MergeIntoJoin(cancelEnd, joinPlace, $"{scopeId}_cs_merge_cancel");

        _currentOutput = joinPlace;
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
    /// Internal: mark that subsequent building happens inside a concurrent (Fork) region, so a
    /// RecoveryPoint authored there is rejected as not being a sequential cut.
    /// </summary>
    internal void EnterConcurrentRegion() => _concurrencyDepth++;

    /// <summary>Internal: leave a concurrent (Fork) region.</summary>
    internal void ExitConcurrentRegion() => _concurrencyDepth--;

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
        
        // Create XOR-split routing activity (carries the decision id so it can name itself in the
        // not-mutually-exclusive warning).
        _splitActivity = new XorSplitActivity(_decisionId + "_split", _decisionId);
        _decisionTransition = _parent.AddTransition(_splitActivity.Id);
        _parent.RegisterTransitionActivity(_splitActivity.Id, _splitActivity);
        _parent.AddArc<NormalArc>(_input, _decisionTransition);
    }

    /// <summary>
    /// Add a then/when branch with condition. Branches are first-match-wins: a token is routed to
    /// this branch only if no <em>earlier</em> branch's condition matched, so overlapping guards
    /// resolve by declaration order rather than fanning the token down several branches. (If more
    /// than one branch's raw condition is true at runtime the split logs a not-mutually-exclusive
    /// warning — see <see cref="XorSplitActivity"/>.)
    /// </summary>
    public DecisionBuilder Then(Func<IDictionary<string, object>, bool> condition, Action<BranchBuilder> configure)
    {
        // First-match-wins: exclude every earlier branch's guard. The exclusion is evaluated first,
        // so once an earlier branch matches this branch short-circuits without re-checking its own
        // condition. The union of all branch arc-guards telescopes to OR(raw conditions), so the
        // else guard (!any raw condition) stays correct.
        var priorGuards = _branches.Select(b => b.Condition).ToArray();
        Func<IDictionary<string, object>, bool> arcGuard =
            priorGuards.Length == 0
                ? condition
                : ctx => !priorGuards.Any(g => g(ctx)) && condition(ctx);

        var branchStart = _parent.AddPlace(_decisionId + "_branch_" + _branches.Count);
        _parent.AddArcWithGuard(_decisionTransition, branchStart, arcGuard);

        // Give the split the raw (un-excluded) guard so it can detect and warn on overlap.
        _splitActivity.AddBranchGuard(condition);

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
        var joinPlace = _parent.AddPlace(joinId + "_p");
        var mergeIndex = 0;

        foreach (var (_, branch, _) in _branches)
        {
            var branchOutput = branch.GetOutput();
            var mergeTransitionId = $"{joinId}_merge_{mergeIndex++}";
            var mergeActivity = new XorJoinActivity(mergeTransitionId);
            var mergeTransition = _parent.AddTransition(mergeTransitionId);
            _parent.RegisterTransitionActivity(mergeTransitionId, mergeActivity);
            _parent.AddArc<NormalArc>(branchOutput, mergeTransition);
            _parent.AddArc<NormalArc>(mergeTransition, joinPlace);
        }

        if (_elseBranch != null && _elseStart != null)
        {
            var elseGuard = new Func<IDictionary<string, object>, bool>(ctx =>
                !_branches.Any(b => b.Condition(ctx)));
            _parent.AddArcWithGuard(_decisionTransition, _elseStart, elseGuard);

            var elseOutput = _elseBranch.GetOutput();
            var elseMergeTransitionId = $"{joinId}_merge_else";
            var elseMergeActivity = new XorJoinActivity(elseMergeTransitionId);
            var elseMergeTransition = _parent.AddTransition(elseMergeTransitionId);
            _parent.RegisterTransitionActivity(elseMergeTransitionId, elseMergeActivity);
            _parent.AddArc<NormalArc>(elseOutput, elseMergeTransition);
            _parent.AddArc<NormalArc>(elseMergeTransition, joinPlace);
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

    public ForkBuilder(ActivityWorkflowBuilder parent, Place input, string forkId)
    {
        _parent = parent;
        _input = input;
        _forkId = forkId;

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
        // A Fork branch runs concurrently with its siblings, so anything built inside it is in a
        // concurrent region — a RecoveryPoint here would not be a sequential cut and is rejected.
        _parent.EnterConcurrentRegion();
        try { configure(branch); }
        finally { _parent.ExitConcurrentRegion(); }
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

    /// <summary>Add an activity to this branch with a per-step execution timeout.</summary>
    public BranchBuilder Activity(Activity activity, TimeSpan timeout)
    {
        return WithBranchContext(() => _parent.Activity(activity, timeout));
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
    /// Add a message-or-timeout race to this branch (see
    /// <see cref="ActivityWorkflowBuilder.ReceiveOrTimeout(string,string,Action{BranchBuilder},TimeSpan,Action{BranchBuilder})"/>).
    /// </summary>
    public BranchBuilder ReceiveOrTimeout(
        string messageType, string correlationKey,
        Action<BranchBuilder> onReply, TimeSpan timeout, Action<BranchBuilder> onTimeout)
    {
        return WithBranchContext(() => _parent.ReceiveOrTimeout(
            messageType, correlationKey, onReply, timeout, onTimeout));
    }

    /// <summary>Stable-id overload — see <see cref="ActivityWorkflowBuilder.ReceiveOrTimeout(string,string,string,Action{BranchBuilder},TimeSpan,Action{BranchBuilder})"/>.</summary>
    public BranchBuilder ReceiveOrTimeout(
        string id, string messageType, string correlationKey,
        Action<BranchBuilder> onReply, TimeSpan timeout, Action<BranchBuilder> onTimeout)
    {
        return WithBranchContext(() => _parent.ReceiveOrTimeout(
            id, messageType, correlationKey, onReply, timeout, onTimeout));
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

    /// <summary>Stable-id overload — see <see cref="ActivityWorkflowBuilder.Fork(string,Action{ForkBuilder})"/>.</summary>
    public BranchBuilder Fork(string forkId, Action<ForkBuilder> configure)
    {
        return WithBranchContext(() => _parent.Fork(forkId, configure));
    }

    /// <summary>Add a sub-workflow step within this branch (stable id) — see
    /// <see cref="ActivityWorkflowBuilder.SubWorkflow(string,WorkflowNet,WorkflowEngine)"/>.</summary>
    public BranchBuilder SubWorkflow(string id, WorkflowNet childWorkflow, WorkflowEngine engine)
    {
        return WithBranchContext(() => _parent.SubWorkflow(id, childWorkflow, engine));
    }

    /// <summary>
    /// Add a while loop within this branch
    /// </summary>
    public BranchBuilder Repeat(string repeatId, Action<RepeatBuilder> configure)
    {
        return WithBranchContext(() => _parent.Repeat(repeatId, configure));
    }

    /// <summary>
    /// Add a recovery point within this branch. Allowed in a Decision (XOR) branch — only one
    /// branch runs, so the entry is still a sequential cut — but rejected inside a Fork branch.
    /// </summary>
    public BranchBuilder RecoveryPoint(string scopeId, Action<BranchBuilder> configure, int maxRetries = 0)
    {
        return WithBranchContext(() => _parent.RecoveryPoint(scopeId, configure, maxRetries));
    }

    /// <summary>Add a recovery point with an explicit resume policy within this branch.</summary>
    public BranchBuilder RecoveryPoint(string scopeId, Action<BranchBuilder> configure, RecoveryPolicy policy)
    {
        return WithBranchContext(() => _parent.RecoveryPoint(scopeId, configure, policy));
    }

    /// <summary>Add a cancellation scope within this branch — see
    /// <see cref="ActivityWorkflowBuilder.CancelScope"/>.</summary>
    public BranchBuilder CancelScope(
        string scopeId, string cancelMessageType, string correlationKey,
        Action<BranchBuilder> body, Action<BranchBuilder> onCancel)
    {
        return WithBranchContext(() => _parent.CancelScope(
            scopeId, cancelMessageType, correlationKey, body, onCancel));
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
