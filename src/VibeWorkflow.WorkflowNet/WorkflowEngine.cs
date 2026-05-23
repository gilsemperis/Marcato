using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VibeWorkflow.PetriNet;

namespace VibeWorkflow.WorkflowNet;

/// <summary>
/// Workflow Engine - Executes workflow instances defined as workflow nets (WF-nets)
///
/// Semantic Foundation:
/// This engine implements the formal execution semantics defined by W.M.P. van der Aalst in:
/// - "Modelling and analysing workflow using a Petri-net based approach" (1994)
/// - "The Application of Petri Nets to Workflow Management" (1998)
///
/// Key Concepts:
/// 1. Transition Enabling (van der Aalst Definition 1):
///    A transition is enabled if each input place contains at least one token.
///    Extended with guard conditions (transition-level and arc-level boolean predicates).
///
/// 2. Transition Firing (van der Aalst Definition 1):
///    Consume tokens from input places → execute activity → produce tokens in output places.
///
/// 3. Token Data (van der Aalst Colored Petri Nets):
///    Tokens carry arbitrary data (TokenData) representing workflow attributes.
///
/// 4. Arc Semantics:
///    NormalArc / ResetArc / ReadArc / InhibitorArc — see Arc.cs.
///
/// 5. Routing Constructs (van der Aalst Section 4.2):
///    AND-split/join, XOR-split/join, End.
///
/// Event Sourcing:
/// The engine publishes a WorkflowEvent for every lifecycle change through IWorkflowEventStore.
/// The ordered event log is both the audit trail and the source of truth for recovery.
/// A TransitionStarted event with no matching TransitionCompleted marks the crash point;
/// because activities are idempotent the transition can be safely re-fired on restart.
///
/// Snapshots:
/// ISnapshotPolicy controls when the engine captures a WorkflowSnapshot via ISnapshotStore.
/// On recovery: load the latest snapshot to reconstruct the marking, then replay only
/// events with SequenceNumber > snapshot.EventSequenceNumber.
/// </summary>
public class WorkflowEngine
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IWorkflowEventStore _eventStore;
    private readonly ISnapshotStore _snapshotStore;
    private readonly ISnapshotPolicy _snapshotPolicy;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;

    public WorkflowEngine(
        IServiceProvider? serviceProvider = null,
        IWorkflowEventStore? eventStore = null,
        ISnapshotStore? snapshotStore = null,
        ISnapshotPolicy? snapshotPolicy = null)
    {
        _serviceProvider = serviceProvider ?? new DefaultServiceProvider();
        _eventStore = eventStore ?? NullWorkflowEventStore.Instance;
        _snapshotStore = snapshotStore ?? NullSnapshotStore.Instance;
        _snapshotPolicy = snapshotPolicy ?? NeverSnapshotPolicy.Instance;
        _loggerFactory = _serviceProvider.GetService(typeof(ILoggerFactory)) as ILoggerFactory
            ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger<WorkflowEngine>();
    }

    /// <summary>
    /// Create a new workflow instance and place the initial token in the source place.
    /// Publishes WorkflowStartedEvent.
    /// </summary>
    public WorkflowInstance CreateInstance(
        WorkflowNet workflow,
        string? instanceId = null,
        IDictionary<string, object>? initialData = null)
    {
        if (workflow == null) throw new ArgumentNullException(nameof(workflow));
        if (!workflow.IsWorkflowNet())
            throw new InvalidOperationException("Provided net is not a valid workflow net");

        var id = instanceId ?? Guid.NewGuid().ToString();

        // The definition is shared and never mutated; all per-instance state lives
        // in the marking. Place the initial token on the source place.
        var marking = new Marking();
        var instance = new WorkflowInstance(id, workflow, marking)
        {
            Status = WorkflowInstanceStatus.Pending
        };

        if (initialData != null)
        {
            foreach (var kvp in initialData)
                instance.Variables[kvp.Key] = kvp.Value;
        }

        var sourcePlace = workflow.SourcePlace;
        if (sourcePlace != null)
        {
            var token = new PetriNet.Token();
            if (initialData != null)
            {
                foreach (var kvp in initialData)
                    token.Data.SetValue(kvp.Key, kvp.Value);
            }
            marking.Add(sourcePlace, token);
        }

        _logger.LogDebug("Workflow instance created: {InstanceId}", id);

        var startEvent = new WorkflowStartedEvent
        {
            WorkflowInstanceId = id,
            WorkflowName = workflow.Name ?? string.Empty,
            InitialData = initialData != null
                ? new Dictionary<string, object>(initialData)
                : new Dictionary<string, object>()
        };
        _ = _eventStore.AppendAsync(startEvent);

        return instance;
    }

    /// <summary>
    /// Fire all currently-enabled transitions concurrently (one round of the Petri net step rule).
    /// Returns true if at least one transition fired, false if the workflow is complete or deadlocked.
    /// </summary>
    public async Task<bool> StepInstance(WorkflowInstance instance)
    {
        if (instance == null) throw new ArgumentNullException(nameof(instance));

        if (instance.Status != WorkflowInstanceStatus.Pending &&
            instance.Status != WorkflowInstanceStatus.Running)
            throw new InvalidOperationException($"Cannot step instance in {instance.Status} status");

        if (instance.IsComplete)
        {
            instance.Status = WorkflowInstanceStatus.Completed;
            instance.CompletedAt = DateTime.UtcNow;
            _logger.LogInformation("Workflow completed: {InstanceId}", instance.Id);
            return false;
        }

        instance.Status = WorkflowInstanceStatus.Running;

        var enabledTransitions = instance.Workflow.GetEnabledTransitions(instance.Marking).ToList();
        if (!enabledTransitions.Any())
        {
            instance.Status = WorkflowInstanceStatus.Failed;
            var deadlock = new InvalidOperationException(
                "No enabled transitions and workflow is not complete (deadlock)");
            instance.Error = deadlock;
            _logger.LogWarning("Deadlock in workflow {InstanceId}: {Message}", instance.Id, deadlock.Message);
            return false;
        }

        // ===== VAN DER AALST STEP RULE — maximal concurrent firing =====
        // Reserve (consume input tokens) for ALL enabled transitions synchronously before
        // launching any async work. This is the conflict-resolution gate: if two transitions
        // compete for the same token (XOR-conflict), the first reservation wins and the
        // second TryReserve call finds the place empty and returns null.
        var reserved = enabledTransitions
            .Select(t => TryReserveTransition(instance, t))
            .Where(r => r != null)
            .Cast<ReservedTransition>()
            .ToList();

        if (!reserved.Any()) return false;

        // Execute all reserved transitions concurrently.
        // Each task publishes its own TransitionStarted/Completed/Failed events.
        var tasks = reserved.Select(r => ExecuteReservedTransitionAsync(instance, r)).ToList();
        try
        {
            // Quiesce: Task.WhenAll completes only after every in-flight task in this step
            // finishes, so the marking and log are stable before we unwind.
            await Task.WhenAll(tasks);
        }
        catch
        {
            // Each failing activity task already published its TransitionFailedEvent and threw
            // an ActivityFailureException carrying the failing transition's identity.
            var firstEx = tasks
                .Where(t => t.IsFaulted)
                .Select(t => t.Exception?.InnerExceptions.FirstOrDefault())
                .FirstOrDefault(e => e != null);

            var afe = firstEx as ActivityFailureException;
            var error = new WorkflowError
            {
                WorkflowInstanceId = instance.Id,
                FailedTransitionId = afe?.TransitionId ?? string.Empty,
                FailedActivityId = afe?.ActivityId ?? string.Empty,
                FailedActivityType = afe?.ActivityType ?? string.Empty,
                Exception = afe?.InnerException ?? firstEx ?? new InvalidOperationException("Unknown workflow failure")
            };
            instance.Error = error.Exception;

            // Recover: roll back to the innermost recovery point and resume if its budget allows,
            // else escalate outward; with no recovery point active this is a total abort. A true
            // result means the scope resumed and ExecuteToCompletion should keep stepping.
            return await RunRecoveryAsync(instance, error);
        }

        return true;
    }

    /// <summary>
    /// Run the workflow to completion (or failure), snapshotting according to policy.
    /// </summary>
    public async Task<WorkflowInstance> ExecuteToCompletion(WorkflowInstance instance, int maxSteps = 1000)
    {
        if (instance == null) throw new ArgumentNullException(nameof(instance));

        int roundsExecuted = 0;
        int stepsSinceSnapshot = 0;

        while (roundsExecuted < maxSteps &&
               !instance.IsComplete &&
               instance.Status is WorkflowInstanceStatus.Pending or WorkflowInstanceStatus.Running)
        {
            var stepped = await StepInstance(instance);
            if (!stepped) break;

            roundsExecuted++;
            stepsSinceSnapshot++;

            if (_snapshotPolicy.ShouldSnapshot(instance, stepsSinceSnapshot))
            {
                // The snapshot covers the log up to the last event appended this step,
                // so EventSequenceNumber is a valid replay/compensation bound.
                var snapshot = SnapshotHelper.Capture(instance, instance.LastEventSequence);
                await _snapshotStore.SaveAsync(snapshot);
                stepsSinceSnapshot = 0;
            }
        }

        if (roundsExecuted >= maxSteps && !instance.IsComplete)
            _logger.LogWarning("Max rounds ({MaxSteps}) reached before completion for {InstanceId}", maxSteps, instance.Id);

        if (instance.Status == WorkflowInstanceStatus.Running && instance.IsComplete)
        {
            instance.Status = WorkflowInstanceStatus.Completed;
            instance.CompletedAt = DateTime.UtcNow;
            _logger.LogInformation("Workflow completed: {InstanceId}", instance.Id);

            await AppendAsync(instance, new WorkflowCompletedEvent
            {
                WorkflowInstanceId = instance.Id,
                WorkflowName = instance.Workflow.Name ?? string.Empty
            });
        }

        return instance;
    }

    // Holds everything needed to execute a transition after input tokens are reserved.
    private sealed record ReservedTransition(
        Transition Transition,
        Activity Activity,
        List<(Arc Arc, Place Place, List<PetriNet.Token> Tokens)> InputSlots,
        TokenData MergedInputData);

    /// <summary>
    /// Synchronously check whether a transition is enabled, then atomically consume its input
    /// tokens. Returns null if the transition cannot fire (not enabled, guard false, etc.).
    /// Must be called on the engine thread before any concurrent tasks are launched.
    /// </summary>
    private ReservedTransition? TryReserveTransition(WorkflowInstance instance, Transition transition)
    {
        var activity = instance.Workflow.GetTransitionActivity(transition.Id);
        if (activity == null)
        {
            _logger.LogError("No activity registered for transition {TransitionId}", transition.Id);
            return null;
        }

        // ===== VAN DER AALST TRANSITION ENABLING (Definition 1, Section 3.1) =====
        var incomingArcs = transition.IncomingArcs.ToList();
        if (!incomingArcs.Any())
        {
            _logger.LogWarning("Transition {TransitionId} has no input arcs", transition.Id);
            return null;
        }

        var inputSlots = new List<(Arc Arc, Place Place, List<PetriNet.Token> Tokens)>();
        foreach (var arc in incomingArcs)
        {
            if (arc.Source is not Place inputPlace)
            {
                _logger.LogError("Transition {TransitionId} has incoming arc from non-place: {SourceId}", transition.Id, arc.Source.Id);
                return null;
            }

            if (arc is InhibitorArc)
            {
                inputSlots.Add((arc, inputPlace, new List<PetriNet.Token>()));
                continue;
            }

            if (arc is ResetArc resetArc)
            {
                // Reset arcs never gate enabling and never block reservation. They drain
                // the place at fire time (handled in the consumption loop below). Capture
                // the cleared tokens' data only when PreserveTokenData is requested;
                // otherwise pass an empty slot so discarded tokens do not pollute the
                // transition's merged input data.
                var preserved = resetArc.PreserveTokenData
                    ? instance.Marking.TokensAt(inputPlace).ToList()
                    : new List<PetriNet.Token>();
                inputSlots.Add((arc, inputPlace, preserved));
                continue;
            }

            if (!arc.CanTransfer(instance.Marking.CountAt(inputPlace)))
            {
                _logger.LogDebug("Input place {PlaceId} does not satisfy arc requirements for {TransitionId}", inputPlace.Id, transition.Id);
                return null;
            }

            var tokenCount = arc.Weight;
            var selectedTokens = instance.Marking.TokensAt(inputPlace).Take(tokenCount).ToList();
            if (selectedTokens.Count < tokenCount)
            {
                _logger.LogDebug("Input place {PlaceId} lacks required tokens for {TransitionId}", inputPlace.Id, transition.Id);
                return null;
            }

            inputSlots.Add((arc, inputPlace, selectedTokens));
        }

        // ===== VAN DER AALST GUARD CONDITIONS =====
        var mergedInputData = MergeInputData(inputSlots.SelectMany(s => s.Tokens));
        if (!transition.Guard(ToDictionary(mergedInputData)))
        {
            _logger.LogDebug("Transition guard evaluated false: {TransitionId}", transition.Id);
            return null;
        }

        // ===== TOKEN RESERVATION — consume input tokens before launching the async task =====
        // This is the XOR-conflict resolution gate: if two transitions compete for the same token,
        // whichever is reserved first wins; the other's TryReserve will find the place empty.
        foreach (var (arc, place, tokens) in inputSlots)
        {
            if (arc is NormalArc)
            {
                foreach (var token in tokens) instance.Marking.Remove(place, token);
            }
            else if (arc is ResetArc)
            {
                instance.Marking.Clear(place);
            }
            // ReadArc and InhibitorArc do not consume tokens
        }

        return new ReservedTransition(transition, activity, inputSlots, mergedInputData);
    }

    /// <summary>
    /// Execute a reserved transition asynchronously. Input tokens are already consumed.
    /// Publishes TransitionStarted, then TransitionCompleted or TransitionFailed, and places
    /// output tokens in downstream places. Throws on activity failure so Task.WhenAll aggregates it.
    /// </summary>
    private async Task ExecuteReservedTransitionAsync(WorkflowInstance instance, ReservedTransition reserved)
    {
        var (transition, activity, _, mergedInputData) = reserved;

        var inputToken = new PetriNet.Token();
        foreach (var key in mergedInputData.Keys)
            inputToken.Data.SetValue(key, mergedInputData.GetValue<object>(key));

        var activityLogger = _loggerFactory.CreateLogger(activity.ActivityType);
        var context = new ActivityContext(
            instance.Id,
            instance.Workflow.Name,
            instance.Variables,
            _serviceProvider,
            activityLogger);

        var tokenAdapter = new TokenAdapter(inputToken);

        // Publish TransitionStarted before executing — on recovery a started-but-not-completed
        // transition identifies the crash point and is safe to re-fire (activities are idempotent).
        await AppendAsync(instance, new TransitionStartedEvent
        {
            WorkflowInstanceId = instance.Id,
            WorkflowName = instance.Workflow.Name ?? string.Empty,
            TransitionId = transition.Id,
            ActivityId = activity.Id,
            ActivityType = activity.ActivityType,
            InputData = ToDictionary(mergedInputData)
        });

        _logger.LogDebug("Executing activity: {ActivityId}", activity.Id);
        var startedAt = DateTime.UtcNow;
        TokenData resultData;

        try
        {
            // ===== ACTIVITY EXECUTION =====
            // Activities receive context and token as parameters — stateless, safe to run concurrently.
            resultData = await activity.Execute(context, tokenAdapter)
                ?? throw new InvalidOperationException(
                    $"Activity '{activity.Id}' ({activity.ActivityType}) returned null from Execute(). " +
                    "Activities must return a non-null TokenData instance.");
        }
        catch (Exception ex)
        {
            var duration = DateTime.UtcNow - startedAt;
            _logger.LogError(ex, "Error executing transition {TransitionId}: {Message}", transition.Id, ex.Message);

            await AppendAsync(instance, new TransitionFailedEvent
            {
                WorkflowInstanceId = instance.Id,
                WorkflowName = instance.Workflow.Name ?? string.Empty,
                TransitionId = transition.Id,
                ActivityId = activity.Id,
                ActivityType = activity.ActivityType,
                ErrorMessage = ex.Message,
                ErrorType = ex.GetType().Name,
                Duration = duration
            });

            // Wrap so the step handler can identify the failing transition and build a
            // WorkflowError for compensation. The original exception is preserved as InnerException.
            throw new ActivityFailureException(transition.Id, activity.Id, activity.ActivityType, ex);
        }

        // ===== VAN DER AALST TRANSITION FIRING — token production =====
        // The Marking is internally synchronized, so concurrent production from parallel
        // tasks within a step is safe without an engine-level lock.
        var outgoingArcs = transition.OutgoingArcs.ToList();
        foreach (var arc in outgoingArcs)
        {
            if (!arc.Evaluate(ToDictionary(resultData))) continue;

            if (arc.Target is Place outputPlace)
            {
                for (int i = 0; i < arc.Weight; i++)
                {
                    var outputToken = new PetriNet.Token();
                    foreach (var key in resultData.Keys)
                        outputToken.Data.SetValue(key, resultData.GetValue<object>(key));
                    instance.Marking.Add(outputPlace, outputToken);
                }
            }
        }

        var completedAt = DateTime.UtcNow;
        await AppendAsync(instance, new TransitionCompletedEvent
        {
            WorkflowInstanceId = instance.Id,
            WorkflowName = instance.Workflow.Name ?? string.Empty,
            TransitionId = transition.Id,
            ActivityId = activity.Id,
            ActivityType = activity.ActivityType,
            OutputData = ToDictionary(resultData),
            Duration = completedAt - startedAt
        });

        // Drive the recovery-point stack from the marker transitions as they complete.
        await HandleRecoveryPointMarkerAsync(instance, activity);

        _logger.LogDebug("Activity completed: {ActivityId}", activity.Id);
    }

    /// <summary>
    /// If the just-completed transition is a recovery-point marker, update the per-instance
    /// recovery stack: on entry, snapshot the marking and push a frame; on exit, pop it.
    /// </summary>
    private async Task HandleRecoveryPointMarkerAsync(WorkflowInstance instance, Activity activity)
    {
        if (activity is RecoveryPointEnterActivity enter)
        {
            // The token is now at the scope-start place; this marking is the rollback anchor.
            // The snapshot's sequence number is the enter transition's completion — everything
            // produced inside the scope has a higher sequence and is undone on rollback.
            var snapshot = SnapshotHelper.Capture(instance, instance.LastEventSequence);
            instance.PushRecoveryFrame(new RecoveryFrame(enter.ScopeId, snapshot, enter.Policy));

            await AppendAsync(instance, new RecoveryPointEnteredEvent
            {
                WorkflowInstanceId = instance.Id,
                WorkflowName = instance.Workflow.Name ?? string.Empty,
                ScopeId = enter.ScopeId,
                EntrySequence = snapshot.EventSequenceNumber
            });
            _logger.LogDebug("Recovery point '{ScopeId}' entered (anchor seq {Seq})",
                enter.ScopeId, snapshot.EventSequenceNumber);
        }
        else if (activity is RecoveryPointExitActivity exit)
        {
            instance.PopRecoveryFrame();
            await AppendAsync(instance, new RecoveryPointExitedEvent
            {
                WorkflowInstanceId = instance.Id,
                WorkflowName = instance.Workflow.Name ?? string.Empty,
                ScopeId = exit.ScopeId
            });
            _logger.LogDebug("Recovery point '{ScopeId}' exited cleanly", exit.ScopeId);
        }
    }

    /// <summary>
    /// Capture a point-in-time snapshot of a running instance's marking and variables.
    /// Save the returned snapshot in an ISnapshotStore; pass it to RestartFromSnapshot
    /// on recovery to resume execution from this point without replaying the full event log.
    /// </summary>
    public WorkflowSnapshot CaptureSnapshot(WorkflowInstance instance, long eventSequenceNumber = 0)
    {
        if (instance == null) throw new ArgumentNullException(nameof(instance));
        var seq = eventSequenceNumber != 0 ? eventSequenceNumber : instance.LastEventSequence;
        return SnapshotHelper.Capture(instance, seq);
    }

    /// <summary>
    /// Reconstruct a workflow instance from a snapshot, ready to resume execution.
    /// The returned instance can be passed directly to StepInstance or ExecuteToCompletion.
    ///
    /// Recovery contract:
    ///   - The workflow definition must be structurally identical to the one that
    ///     produced the snapshot (same activity types, same topology).
    ///   - Activities executed before the snapshot must be idempotent: if a
    ///     TransitionStarted event has no matching TransitionCompleted the engine
    ///     will re-fire that transition on the first step after restart.
    /// </summary>
    public WorkflowInstance RestartFromSnapshot(WorkflowNet workflow, WorkflowSnapshot snapshot)
    {
        if (workflow == null) throw new ArgumentNullException(nameof(workflow));
        if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));

        // Rebuild the marking from the snapshot over the shared definition — no clone.
        var marking = new Marking();
        PopulateMarking(workflow, marking, snapshot);

        var instance = new WorkflowInstance(snapshot.WorkflowInstanceId, workflow, marking)
        {
            Status = WorkflowInstanceStatus.Pending
        };

        foreach (var kvp in snapshot.Variables)
            instance.Variables[kvp.Key] = kvp.Value;

        _logger.LogInformation(
            "Workflow instance {InstanceId} reconstructed from snapshot (event seq {SeqNum})",
            snapshot.WorkflowInstanceId, snapshot.EventSequenceNumber);

        return instance;
    }

    /// <summary>
    /// Repair a <em>live</em> instance's marking in place from a snapshot — the internal-repair
    /// half of recovery. Unlike <see cref="RestartFromSnapshot"/> (which builds a new instance),
    /// this resets the current instance's marking and variables to the snapshot, so a rolled-back
    /// scope can resume on the same instance.
    ///
    /// The marking is replaced wholesale, so any interior fork/branch state inside the recovered
    /// scope is wiped without enumerating its places. Variables are reverted too (a true savepoint);
    /// engine-side recovery state (retry budget, the recovery-point stack, the compensation
    /// high-water mark) deliberately lives outside the snapshot and is NOT touched here.
    /// </summary>
    public void RestoreMarking(WorkflowInstance instance, WorkflowSnapshot snapshot)
    {
        if (instance == null) throw new ArgumentNullException(nameof(instance));
        if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));

        instance.Marking.ClearAll();
        PopulateMarking(instance.Workflow, instance.Marking, snapshot);

        instance.Variables.Clear();
        foreach (var kvp in snapshot.Variables)
            instance.Variables[kvp.Key] = kvp.Value;

        _logger.LogInformation(
            "Workflow instance {InstanceId} marking restored from snapshot (event seq {SeqNum})",
            instance.Id, snapshot.EventSequenceNumber);
    }

    /// <summary>Populate a marking from a snapshot's recorded token distribution.</summary>
    private static void PopulateMarking(WorkflowNet workflow, Marking marking, WorkflowSnapshot snapshot)
    {
        var placeMap = workflow.Places.ToDictionary(p => p.Id);
        foreach (var placeMarking in snapshot.Marking)
        {
            if (!placeMap.TryGetValue(placeMarking.PlaceId, out var place)) continue;
            foreach (var tokenSnapshot in placeMarking.Tokens)
            {
                var token = new PetriNet.Token();
                foreach (var kvp in tokenSnapshot.Data)
                    token.Data.SetValue(kvp.Key, kvp.Value);
                marking.Add(place, token);
            }
        }
    }

    /// <summary>
    /// Recover from an unhandled activity failure (van der Aalst recovery), after the step has
    /// quiesced. Walks the recovery-point stack from the innermost frame outward:
    ///
    /// - <b>Roll back to an anchor:</b> compensate the completed activities inside that scope
    ///   (newest sequence first), then if the scope's retry budget allows, restore its entry
    ///   snapshot and resume the body (returns <c>true</c>). Otherwise escalate to the enclosing
    ///   scope.
    /// - <b>Total abort</b> (no, or no more, anchor): compensate the remaining log. Compensated
    ///   is a positive claim that the system rolled itself back, so it requires that real
    ///   compensation was possible — if NO completed activity defines a compensator the failure
    ///   simply stands (status Failed, the pre-recovery behaviour). A compensator that throws
    ///   halts everything as CompensationFailed.
    ///
    /// Compensation is staged across scopes but each completed activity is undone at most once
    /// (tracked per instance), so escalation never double-compensates an inner scope's effects.
    /// </summary>
    /// <returns>True if a scope was rolled back and resumed (keep stepping); false if terminal.</returns>
    private async Task<bool> RunRecoveryAsync(WorkflowInstance instance, WorkflowError error)
    {
        var completedEvents = (await _eventStore.LoadAsync(instance.Id))
            .OfType<TransitionCompletedEvent>()
            .ToList();

        bool announced = false;     // emitted CompensationStartedEvent yet?
        bool anyCompensated = false; // did a real compensator actually run?

        while (true)
        {
            var anchor = instance.PeekRecoveryFrame();
            long floor = anchor?.CompensationFloor ?? 0;

            // Undo completed activities above this floor that define a compensator, newest first.
            var toCompensate = completedEvents
                .Where(e => e.SequenceNumber > floor)
                .OrderByDescending(e => e.SequenceNumber)
                .Select(e => (Event: e, Activity: instance.Workflow.GetTransitionActivity(e.TransitionId)))
                .Where(x => x.Activity != null && HasCompensator(x.Activity!))
                .ToList();

            foreach (var (done, activity) in toCompensate)
            {
                // Skip anything an inner rollback stage already undid — undo each effect once.
                if (!instance.TryMarkCompensated(done.SequenceNumber)) continue;

                if (!announced)
                {
                    await AppendAsync(instance, new CompensationStartedEvent
                    {
                        WorkflowInstanceId = instance.Id,
                        WorkflowName = instance.Workflow.Name ?? string.Empty,
                        FailedActivityId = error.FailedActivityId,
                        FailedTransitionId = error.FailedTransitionId,
                        ErrorMessage = error.Exception.Message,
                        ErrorType = error.Exception.GetType().Name
                    });
                    announced = true;
                }

                // Reconstruct the exact token data this activity produced from its recorded output.
                var ownOutput = new PetriNet.Token();
                foreach (var kvp in done.OutputData)
                    ownOutput.Data.SetValue(kvp.Key, kvp.Value);

                var activityLogger = _loggerFactory.CreateLogger(activity!.ActivityType);
                var context = new ActivityContext(
                    instance.Id, instance.Workflow.Name, instance.Variables, _serviceProvider, activityLogger);

                try
                {
                    await activity.Compensate(context, new TokenAdapter(ownOutput), error);
                    anyCompensated = true;
                    await AppendAsync(instance, new CompensatedEvent
                    {
                        WorkflowInstanceId = instance.Id,
                        WorkflowName = instance.Workflow.Name ?? string.Empty,
                        TransitionId = done.TransitionId,
                        ActivityId = activity.Id,
                        ActivityType = activity.ActivityType
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Compensator failed for transition {TransitionId}: {Message}",
                        done.TransitionId, ex.Message);

                    await AppendAsync(instance, new CompensationFailedEvent
                    {
                        WorkflowInstanceId = instance.Id,
                        WorkflowName = instance.Workflow.Name ?? string.Empty,
                        TransitionId = done.TransitionId,
                        ActivityId = activity.Id,
                        ActivityType = activity.ActivityType,
                        ErrorMessage = ex.Message,
                        ErrorType = ex.GetType().Name
                    });

                    instance.Status = WorkflowInstanceStatus.CompensationFailed;
                    instance.Error = ex;
                    return false;
                }
            }

            if (anchor == null)
            {
                // No (more) recovery scope — the failure terminates the workflow.
                if (anyCompensated)
                {
                    instance.Status = WorkflowInstanceStatus.Compensated;
                    _logger.LogInformation("Workflow {InstanceId} compensated (total abort)", instance.Id);
                }
                else
                {
                    instance.Status = WorkflowInstanceStatus.Failed;
                    await AppendAsync(instance, new WorkflowFailedEvent
                    {
                        WorkflowInstanceId = instance.Id,
                        WorkflowName = instance.Workflow.Name ?? string.Empty,
                        ErrorMessage = error.Exception.Message,
                        ErrorType = error.Exception.GetType().Name
                    });
                    _logger.LogWarning("Workflow {InstanceId} failed; no compensators to run", instance.Id);
                }
                return false;
            }

            // Roll back to this anchor and resume if the policy allows another attempt for this failure.
            var nextAttempt = anchor.AttemptsMade + 1;
            if (anchor.Policy.ShouldResume(nextAttempt, error))
            {
                anchor.AttemptsMade = nextAttempt;
                RestoreMarking(instance, anchor.Snapshot);

                var backoff = anchor.Policy.BackoffFor(nextAttempt);
                await AppendAsync(instance, new RecoveryPointRolledBackEvent
                {
                    WorkflowInstanceId = instance.Id,
                    WorkflowName = instance.Workflow.Name ?? string.Empty,
                    ScopeId = anchor.ScopeId,
                    FailedActivityId = error.FailedActivityId,
                    AttemptNumber = nextAttempt,
                    RemainingRetries = Math.Max(0, anchor.Policy.MaxAttempts - nextAttempt),
                    BackoffMs = (long)backoff.TotalMilliseconds,
                    ErrorMessage = error.Exception.Message,
                    ErrorType = error.Exception.GetType().Name
                });

                // The resumed attempt produces fresh events; advance the floor past this failed
                // attempt so a later rollback of the same scope does not re-undo it.
                anchor.CompensationFloor = instance.LastEventSequence;

                // Wait out the backoff before re-arming forward firing.
                if (backoff > TimeSpan.Zero)
                    await Task.Delay(backoff);

                instance.Status = WorkflowInstanceStatus.Running;
                _logger.LogInformation(
                    "Recovery point '{ScopeId}' rolled back for attempt {Attempt} (backoff {Backoff} ms)",
                    anchor.ScopeId, nextAttempt, backoff.TotalMilliseconds);
                return true; // resume stepping from the restored marking
            }

            // Policy declined to resume (budget exhausted or failure not retryable) — escalate to
            // the enclosing scope (or total abort if none).
            instance.PopRecoveryFrame();
            await AppendAsync(instance, new RecoveryPointEscalatedEvent
            {
                WorkflowInstanceId = instance.Id,
                WorkflowName = instance.Workflow.Name ?? string.Empty,
                ScopeId = anchor.ScopeId,
                FailedActivityId = error.FailedActivityId,
                ErrorMessage = error.Exception.Message,
                ErrorType = error.Exception.GetType().Name
            });
            _logger.LogInformation("Recovery point '{ScopeId}' exhausted its budget; escalating", anchor.ScopeId);
        }
    }

    /// <summary>True if the activity's concrete type overrides the no-op Activity.Compensate.</summary>
    private static bool HasCompensator(Activity activity)
    {
        var method = activity.GetType().GetMethod(
            nameof(Activity.Compensate),
            new[] { typeof(IActivityContext), typeof(IToken), typeof(WorkflowError) });
        return method is not null && method.DeclaringType != typeof(Activity);
    }

    // ─── Helpers ────────────────────────────────────────────────────────────

    /// <summary>Append an event and record its assigned sequence number on the instance.</summary>
    private async Task AppendAsync(WorkflowInstance instance, WorkflowEvent evt)
    {
        var seq = await _eventStore.AppendAsync(evt);
        instance.RecordEventSequence(seq);
    }

    private static TokenData MergeInputData(IEnumerable<PetriNet.Token> inputTokens)
    {
        // Last-write-wins: when parallel branches both set the same key, the last branch
        // processed wins. Each branch should only set keys it owns to avoid ambiguity.
        var merged = new TokenData();
        foreach (var token in inputTokens)
        {
            foreach (var key in token.Data.Keys)
                merged.SetValue(key, token.Data.GetValue<object>(key));
        }
        return merged;
    }

    private static Dictionary<string, object> ToDictionary(TokenData tokenData)
    {
        var dict = new Dictionary<string, object>();
        foreach (var key in tokenData.Keys)
            dict[key] = tokenData.GetValue<object>(key);
        return dict;
    }

}

/// <summary>Default service provider that returns null for all services.</summary>
internal class DefaultServiceProvider : IServiceProvider
{
    public object? GetService(Type serviceType) => null;
}
