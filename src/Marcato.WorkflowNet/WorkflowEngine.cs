using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Marcato.PetriNet;

namespace Marcato.WorkflowNet;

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
/// The engine publishes a WorkflowEvent for every lifecycle change through IWorkflowEventLog.
/// The ordered event log is both the audit trail and the source of truth for recovery.
/// A TransitionStarted event with no matching TransitionCompleted marks the crash point;
/// because activities are idempotent the transition can be safely re-fired on restart.
/// Streaming consumption (audit feeds, dashboards) is a separate IWorkflowEventStream concern;
/// the engine doesn't need that interface and doesn't take it.
///
/// Snapshots:
/// ISnapshotPolicy controls when the engine captures a WorkflowSnapshot via ISnapshotStore.
/// On recovery: load the latest snapshot to reconstruct the marking, then replay only
/// events with SequenceNumber > snapshot.EventSequenceNumber.
/// </summary>
public class WorkflowEngine
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IWorkflowEventLog _log;
    private readonly ISnapshotStore _snapshotStore;
    private readonly ISnapshotPolicy _snapshotPolicy;
    private readonly ICorrelationStore _correlationStore;
    private readonly IDeadlineStore _deadlineStore;
    private readonly TimeProvider _timeProvider;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;

    // Per-instance locks so that concurrent Resume()/ExpireWait() calls for the same instance are
    // serialized. Entries are never removed; locks are lightweight and instances are finite.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _resumeLocks = new();

    public WorkflowEngine(
        IServiceProvider? serviceProvider = null,
        IWorkflowEventLog? eventLog = null,
        ISnapshotStore? snapshotStore = null,
        ISnapshotPolicy? snapshotPolicy = null,
        ICorrelationStore? correlationStore = null,
        IDeadlineStore? deadlineStore = null,
        TimeProvider? timeProvider = null)
    {
        _serviceProvider = serviceProvider ?? new DefaultServiceProvider();
        _log = eventLog ?? NullWorkflowEventLog.Instance;
        _snapshotStore = snapshotStore ?? NullSnapshotStore.Instance;
        _snapshotPolicy = snapshotPolicy ?? NeverSnapshotPolicy.Instance;
        _correlationStore = correlationStore ?? NullCorrelationStore.Instance;
        _deadlineStore = deadlineStore ?? NullDeadlineStore.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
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
        _ = _log.AppendAsync(startEvent);

        return instance;
    }

    /// <summary>
    /// Fire all currently-enabled transitions concurrently (one round of the Petri net step rule).
    /// Returns true if at least one transition fired, false if the workflow is complete or deadlocked.
    /// </summary>
    public async Task<bool> StepInstance(WorkflowInstance instance, CancellationToken cancellationToken = default)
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

        // ===== ELIGIBILITY PARTITION =====
        // Each transition decides for itself whether it may fire now (CanAutoFire). A message
        // wait reports false until Resume() delivers its payload; ordinary transitions always
        // fire when enabled. Transitions that decline become the set we may park on.
        var eligible = new List<Transition>();
        var waits = new List<Transition>();
        foreach (var t in enabledTransitions)
            (CanAutoFire(instance, t) ? eligible : waits).Add(t);

        if (!eligible.Any())
        {
            if (waits.Any())
            {
                // Token(s) resting before transitions that are waiting for an external trigger:
                // park the instance (snapshot + register correlations + Waiting status).
                await ParkInstanceAsync(instance, waits);
                return false;
            }

            instance.Status = WorkflowInstanceStatus.Failed;
            var deadlock = new InvalidOperationException(
                "No enabled transitions and workflow is not complete (deadlock)");
            instance.Error = deadlock;
            _logger.LogWarning("Deadlock in workflow {InstanceId}: {Message}", instance.Id, deadlock.Message);
            return false;
        }

        // ===== VAN DER AALST STEP RULE — maximal concurrent firing =====
        // Reserve (consume input tokens) for ALL eligible transitions synchronously before
        // launching any async work. This is the conflict-resolution gate: if two transitions
        // compete for the same token (XOR-conflict), the first reservation wins and the
        // second TryReserve call finds the place empty and returns null.
        var reserved = eligible
            .Select(t => TryReserveTransition(instance, t))
            .Where(r => r != null)
            .Cast<ReservedTransition>()
            .ToList();

        if (!reserved.Any()) return false;

        // Execute all reserved transitions concurrently.
        // Each task publishes its own TransitionStarted/Completed/Failed events.
        var tasks = reserved.Select(r => ExecuteReservedTransitionAsync(instance, r, cancellationToken)).ToList();
        try
        {
            // Quiesce: Task.WhenAll completes only after every in-flight task in this step
            // finishes, so the marking and log are stable before we unwind.
            await Task.WhenAll(tasks);
        }
        catch
        {
            // Host/instance cancellation is a deliberate stop, not a recoverable failure — let it
            // bubble out rather than routing it through compensation/recovery.
            if (cancellationToken.IsCancellationRequested) throw;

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
    public async Task<WorkflowInstance> ExecuteToCompletion(
        WorkflowInstance instance, int maxSteps = 1000, CancellationToken cancellationToken = default)
    {
        if (instance == null) throw new ArgumentNullException(nameof(instance));

        int roundsExecuted = 0;
        int stepsSinceSnapshot = 0;

        while (roundsExecuted < maxSteps &&
               !instance.IsComplete &&
               instance.Status is WorkflowInstanceStatus.Pending or WorkflowInstanceStatus.Running)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Honour an operator/host Suspend or Cancel raised since the last step. Checked here, at
            // the step boundary, so the in-flight step has already drained to a consistent marking.
            if (await HonorControlSignalAsync(instance)) return instance;

            var stepped = await StepInstance(instance, cancellationToken);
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

    // ─────────────────────────── Control plane: Suspend / Cancel ───────────────────────────
    // Cancellation is split into named concepts (see docs/CancellationDesign.md). These are the
    // out-of-band, control-plane operations; the host CancellationToken on ExecuteToCompletion stays
    // as the in-flight interrupt mechanism, not the public "cancel this workflow" API.

    /// <summary>
    /// Request that a running instance <b>suspend</b> at the next step boundary (drain). Raise this
    /// from another task while <see cref="ExecuteToCompletion"/> is running; the loop honours it after
    /// the in-flight step settles — snapshotting and setting status
    /// <see cref="WorkflowInstanceStatus.Suspended"/>. Thread-safe.
    /// </summary>
    public void RequestSuspend(WorkflowInstance instance)
    {
        if (instance == null) throw new ArgumentNullException(nameof(instance));
        instance.RequestSuspend();
    }

    /// <summary>
    /// Request that a running instance <b>cancel</b> at the next step boundary (drain). Raise this
    /// from another task while <see cref="ExecuteToCompletion"/> is running. When honoured, completed
    /// activities are compensated (unless <paramref name="compensate"/> is false) and the instance
    /// ends in <see cref="WorkflowInstanceStatus.Cancelled"/>. Thread-safe.
    /// </summary>
    public void RequestCancellation(WorkflowInstance instance, string reason = "", bool compensate = true)
    {
        if (instance == null) throw new ArgumentNullException(nameof(instance));
        instance.RequestCancel(reason, compensate);
    }

    /// <summary>
    /// Suspend an instance that is <em>not</em> currently being stepped (idle, or between manual
    /// StepInstance calls): snapshot a resumable checkpoint and set status
    /// <see cref="WorkflowInstanceStatus.Suspended"/>. For an instance another task is actively
    /// running, use <see cref="RequestSuspend"/>. No-op if already complete or terminal. Resume with
    /// <see cref="RestartFromSnapshot"/> + <see cref="ExecuteToCompletion"/>.
    /// </summary>
    public async Task<WorkflowInstance> SuspendAsync(WorkflowInstance instance)
    {
        if (instance == null) throw new ArgumentNullException(nameof(instance));
        await PerformSuspendAsync(instance);
        instance.ClearControlSignal();
        return instance;
    }

    /// <summary>
    /// Cancel an instance that is <em>not</em> currently being stepped: compensate completed
    /// activities (unless <paramref name="compensate"/> is false) and set status
    /// <see cref="WorkflowInstanceStatus.Cancelled"/>. For an instance another task is actively
    /// running, use <see cref="RequestCancellation"/>. Idempotent: a no-op if already terminal.
    /// </summary>
    public async Task<WorkflowInstance> CancelAsync(WorkflowInstance instance, string reason = "", bool compensate = true)
    {
        if (instance == null) throw new ArgumentNullException(nameof(instance));
        await PerformCancellationAsync(instance, reason, compensate);
        instance.ClearControlSignal();
        return instance;
    }

    /// <summary>
    /// Honour a pending control signal at a step boundary. Returns true if a signal was acted on (the
    /// caller should stop stepping); false if there was no signal, or it was a no-op (e.g. suspend of
    /// an already-complete instance, which lets the loop finalize completion normally).
    /// </summary>
    private async Task<bool> HonorControlSignalAsync(WorkflowInstance instance)
    {
        switch (instance.ControlSignal)
        {
            case ControlSignal.Suspend:
                var suspended = await PerformSuspendAsync(instance);
                instance.ClearControlSignal();
                return suspended;
            case ControlSignal.Cancel:
                var cancelled = await PerformCancellationAsync(instance, instance.CancelReason, instance.CancelCompensate);
                instance.ClearControlSignal();
                return cancelled;
            default:
                return false;
        }
    }

    /// <summary>Snapshot a resumable checkpoint and set status Suspended. Returns false if it was a no-op.</summary>
    private async Task<bool> PerformSuspendAsync(WorkflowInstance instance)
    {
        if (instance.IsComplete || IsTerminal(instance.Status)) return false;

        instance.Status = WorkflowInstanceStatus.Suspended;

        await AppendAsync(instance, new WorkflowSuspendedEvent
        {
            WorkflowInstanceId = instance.Id,
            WorkflowName = instance.Workflow.Name ?? string.Empty,
            WaitingTransitionId = string.Empty,   // operator suspend: not parked on a specific wait
            MessageType = string.Empty,
            CorrelationValue = string.Empty,
            Deadline = null
        });

        // Snapshot after the status flip, so the checkpoint reflects Suspended — a consistent,
        // resumable recovery point (resume via RestartFromSnapshot + ExecuteToCompletion).
        var snapshot = SnapshotHelper.Capture(instance, instance.LastEventSequence);
        await _snapshotStore.SaveAsync(snapshot);

        _logger.LogInformation("Workflow {InstanceId} suspended at step boundary", instance.Id);
        return true;
    }

    /// <summary>
    /// Compensate the whole case (unless compensate=false) and set status Cancelled. Returns false if
    /// it was a no-op (already terminal). On a compensator failure, settles to CompensationFailed.
    /// </summary>
    private async Task<bool> PerformCancellationAsync(WorkflowInstance instance, string reason, bool compensate)
    {
        if (IsTerminal(instance.Status)) return false;   // idempotent: already in a terminal state

        instance.Status = WorkflowInstanceStatus.Cancelling;

        await AppendAsync(instance, new WorkflowCancellationRequestedEvent
        {
            WorkflowInstanceId = instance.Id,
            WorkflowName = instance.Workflow.Name ?? string.Empty,
            Reason = reason,
            Compensate = compensate
        });

        // Cancellation reuses the failure spine, with a Cancelled cause: compensate the whole case
        // (floor 0 — ignore recovery scopes; there is no retry on cancel) and end Cancelled.
        var cause = new WorkflowError
        {
            WorkflowInstanceId = instance.Id,
            FailedTransitionId = string.Empty,
            FailedActivityId = string.Empty,
            FailedActivityType = string.Empty,
            Exception = new OperationCanceledException(
                string.IsNullOrEmpty(reason) ? "Workflow cancelled" : reason),
            Kind = WorkflowErrorKind.Cancelled
        };

        var progress = new CompensationProgress();
        if (compensate)
        {
            var completed = (await _log.ReadInstanceAsync(instance.Id))
                .OfType<TransitionCompletedEvent>()
                .ToList();

            // A compensator threw: status is now CompensationFailed; leave it for intervention.
            if (!await CompensateAboveFloorAsync(instance, cause, floor: 0, completed, progress))
                return true;
        }

        instance.Status = WorkflowInstanceStatus.Cancelled;
        instance.CompletedAt = DateTime.UtcNow;

        await AppendAsync(instance, new WorkflowCancelledEvent
        {
            WorkflowInstanceId = instance.Id,
            WorkflowName = instance.Workflow.Name ?? string.Empty,
            Reason = reason,
            Compensated = progress.AnyCompensated
        });

        _logger.LogInformation(
            "Workflow {InstanceId} cancelled (reason='{Reason}', compensated={Compensated})",
            instance.Id, reason, progress.AnyCompensated);
        return true;
    }

    /// <summary>A status from which the instance runs no further (resumable Suspended/Waiting excluded).</summary>
    private static bool IsTerminal(WorkflowInstanceStatus status) =>
        status is WorkflowInstanceStatus.Completed
               or WorkflowInstanceStatus.Failed
               or WorkflowInstanceStatus.Cancelled
               or WorkflowInstanceStatus.Compensated
               or WorkflowInstanceStatus.CompensationFailed;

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

        // Let the transition fold in any out-of-band input (e.g. a delivered message payload).
        // No-op for ordinary transitions.
        AugmentInputData(instance, transition, mergedInputData);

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
    private async Task ExecuteReservedTransitionAsync(
        WorkflowInstance instance, ReservedTransition reserved, CancellationToken cancellationToken)
    {
        var (transition, activity, _, mergedInputData) = reserved;

        var inputToken = new PetriNet.Token();
        foreach (var key in mergedInputData.Keys)
            inputToken.Data.SetValue(key, mergedInputData.GetValue<object>(key));

        // Per-step cancellation scope: the host/instance token plus an optional per-step timeout.
        var timeout = instance.Workflow.GetTransitionTimeout(transition.Id);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout is { } limit) cts.CancelAfter(limit);

        var activityLogger = _loggerFactory.CreateLogger(activity.ActivityType);
        var context = new ActivityContext(
            instance.Id,
            instance.Workflow.Name,
            new ReadOnlyDictionary<string, object>(instance.Variables),
            _serviceProvider,
            activityLogger,
            instance.Workflow.GetTransitionConfig(transition.Id),
            cts.Token);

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
            // Run under cancellation so a per-step timeout (or host cancellation) stops us waiting and
            // one non-returning activity can't wedge the whole step.
            resultData = await InvokeWithCancellation(activity, context, tokenAdapter, cts.Token)
                ?? throw new InvalidOperationException(
                    $"Activity '{activity.Id}' ({activity.ActivityType}) returned null from Execute(). " +
                    "Activities must return a non-null TokenData instance.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host/instance cancellation — not a step failure. Bubble out so the run stops.
            throw;
        }
        catch (Exception ex)
        {
            var duration = DateTime.UtcNow - startedAt;
            var timedOut = ex is OperationCanceledException && cts.IsCancellationRequested;
            var message = timedOut ? $"Activity timed out after {timeout}" : ex.Message;
            _logger.LogError(ex, "Error executing transition {TransitionId}: {Message}", transition.Id, message);

            await AppendAsync(instance, new TransitionFailedEvent
            {
                WorkflowInstanceId = instance.Id,
                WorkflowName = instance.Workflow.Name ?? string.Empty,
                TransitionId = transition.Id,
                ActivityId = activity.Id,
                ActivityType = activity.ActivityType,
                ErrorMessage = message,
                ErrorType = timedOut ? nameof(TimeoutException) : ex.GetType().Name,
                Duration = duration
            });

            // Wrap so the step handler can identify the failing transition and build a WorkflowError
            // for compensation. A timeout is surfaced as a TimeoutException; the original is preserved.
            var cause = timedOut ? new TimeoutException(message, ex) : ex;
            throw new ActivityFailureException(transition.Id, activity.Id, activity.ActivityType, cause);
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
    /// Run an activity but stop waiting if <paramref name="ct"/> fires (per-step timeout or host
    /// cancellation), so one non-returning activity can't wedge the whole step. If cancellation wins
    /// the race the activity task is left to unwind on its own — cooperative cancellation is
    /// best-effort, and well-behaved activities (e.g. ScriptBlockActivity calling PowerShell.Stop())
    /// observe <see cref="IActivityContext.CancellationToken"/> and stop promptly.
    /// </summary>
    private static async Task<TokenData> InvokeWithCancellation(
        Activity activity, IActivityContext context, IToken token, CancellationToken ct)
    {
        var exec = activity.Execute(context, token);

        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (ct.Register(static s => ((TaskCompletionSource)s!).TrySetResult(), cancelled))
        {
            if (await Task.WhenAny(exec, cancelled.Task).ConfigureAwait(false) == exec)
                return await exec.ConfigureAwait(false);   // completed or faulted on its own
        }

        ct.ThrowIfCancellationRequested();                 // cancellation/timeout won the race
        return await exec.ConfigureAwait(false);           // not reached in practice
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
        var completedEvents = (await _log.ReadInstanceAsync(instance.Id))
            .OfType<TransitionCompletedEvent>()
            .ToList();

        var progress = new CompensationProgress();

        while (true)
        {
            var anchor = instance.PeekRecoveryFrame();
            long floor = anchor?.CompensationFloor ?? 0;

            // Undo completed activities above this floor that define a compensator, newest first.
            if (!await CompensateAboveFloorAsync(instance, error, floor, completedEvents, progress))
                return false;   // a compensator threw; status already set to CompensationFailed

            if (anchor == null)
            {
                // No (more) recovery scope — the failure terminates the workflow.
                if (progress.AnyCompensated)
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

    /// <summary>Carries the "announced once" / "any ran" flags across staged compensation calls.</summary>
    private sealed class CompensationProgress
    {
        public bool Announced;      // emitted CompensationStartedEvent yet?
        public bool AnyCompensated; // did a real compensator actually run?
    }

    /// <summary>
    /// Compensate every completed activity with sequence number above <paramref name="floor"/> that
    /// defines a compensator, newest-first. Shared by failure recovery (per recovery-frame floor) and
    /// control-plane cancellation (floor 0 — the whole case). Returns false and sets status
    /// <see cref="WorkflowInstanceStatus.CompensationFailed"/> if a compensator throws; true otherwise.
    /// <paramref name="progress"/> carries the "announced once" / "any ran" flags across calls so a
    /// staged rollback announces compensation only once.
    /// </summary>
    private async Task<bool> CompensateAboveFloorAsync(
        WorkflowInstance instance, WorkflowError error, long floor,
        List<TransitionCompletedEvent> completedEvents, CompensationProgress progress)
    {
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

            if (!progress.Announced)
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
                progress.Announced = true;
            }

            // Reconstruct the exact token data this activity produced from its recorded output.
            var ownOutput = new PetriNet.Token();
            foreach (var kvp in done.OutputData)
                ownOutput.Data.SetValue(kvp.Key, kvp.Value);

            var activityLogger = _loggerFactory.CreateLogger(activity!.ActivityType);
            var context = new ActivityContext(
                instance.Id, instance.Workflow.Name, new ReadOnlyDictionary<string, object>(instance.Variables),
                _serviceProvider, activityLogger, instance.Workflow.GetTransitionConfig(done.TransitionId));

            try
            {
                await activity.Compensate(context, new TokenAdapter(ownOutput), error);
                progress.AnyCompensated = true;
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

        return true;
    }

    /// <summary>True if the activity's concrete type overrides the no-op Activity.Compensate.</summary>
    private static bool HasCompensator(Activity activity)
    {
        var method = activity.GetType().GetMethod(
            nameof(Activity.Compensate),
            new[] { typeof(IActivityContext), typeof(IToken), typeof(WorkflowError) });
        return method is not null && method.DeclaringType != typeof(Activity);
    }

    // ─── Message-wait: park and resume ──────────────────────────────────────

    /// <summary>
    /// Park the instance on one or more transitions waiting for an external trigger: snapshot
    /// unconditionally, register each correlated message in the store, append a
    /// WorkflowSuspendedEvent per wait, and set status Waiting. ExecuteToCompletion then stops
    /// (loop gates on Running/Pending).
    /// </summary>
    private async Task ParkInstanceAsync(WorkflowInstance instance, List<Transition> waits)
    {
        var openWaits = new List<SnapshotWait>(waits.Count);

        foreach (var wait in waits)
        {
            // A wait may await a correlated message, a deadline, or (in principle) both.
            var awaited = AwaitedMessage(instance, wait);
            var due = await ResolveDeadlineAsync(instance, wait, ct: default);

            if (awaited is { } m && !string.IsNullOrEmpty(m.CorrelationValue))
                await _correlationStore.RegisterAsync(m.MessageType, m.CorrelationValue, instance.Id);

            await AppendAsync(instance, new WorkflowSuspendedEvent
            {
                WorkflowInstanceId = instance.Id,
                WorkflowName = instance.Workflow.Name ?? string.Empty,
                WaitingTransitionId = wait.Id,
                MessageType = awaited?.MessageType ?? string.Empty,
                CorrelationValue = awaited?.CorrelationValue ?? string.Empty,
                Deadline = due
            });

            // Carry the same registrations into the snapshot so they can be rehydrated on restart.
            openWaits.Add(new SnapshotWait
            {
                TransitionId = wait.Id,
                MessageType = awaited?.MessageType ?? string.Empty,
                CorrelationValue = awaited?.CorrelationValue ?? string.Empty,
                Deadline = due
            });

            _logger.LogInformation(
                "Workflow {InstanceId} parked on transition '{TransitionId}' " +
                "(type={MessageType}, correlation={CorrelationValue}, deadline={Deadline})",
                instance.Id, wait.Id, awaited?.MessageType ?? "", awaited?.CorrelationValue ?? "", due);
        }

        instance.Status = WorkflowInstanceStatus.Waiting;

        // Snapshot last, with status=Waiting and the open waits recorded — a complete,
        // self-describing recovery point. The in-memory object may be discarded after this returns;
        // the snapshot is what the correlation/deadline indexes are rebuilt from on restart.
        var snapshot = SnapshotHelper.Capture(instance, instance.LastEventSequence, openWaits);
        await _snapshotStore.SaveAsync(snapshot);
    }

    /// <summary>
    /// Compute and register the deadline for a wait, if it has one. The deadline is anchored at
    /// first park: if one is already registered (a re-park of the same wait), the existing value is
    /// kept so the deadline is not extended. Returns the absolute due time, or null if no deadline.
    /// </summary>
    private async Task<DateTimeOffset?> ResolveDeadlineAsync(WorkflowInstance instance, Transition wait, CancellationToken ct)
    {
        if (AwaitedDeadline(instance, wait) is not { } computed)
            return null;

        var existing = await _deadlineStore.GetAsync(instance.Id, wait.Id, ct);
        var due = existing ?? computed;
        if (existing is null)
            await _deadlineStore.RegisterAsync(instance.Id, wait.Id, due, ct);
        return due;
    }

    /// <summary>
    /// When one branch of a wait wins (a message resumed, or a deadline elapsed), remove the
    /// registrations of the sibling waits sharing the same input place — otherwise a later trigger
    /// for a sibling would reconstitute the (pre-resolution) park snapshot and fire spuriously. The
    /// token is still resting at this point, so sibling correlation values are readable.
    /// </summary>
    private async Task DeregisterSiblingWaitsAsync(WorkflowInstance instance, Transition winner, CancellationToken ct)
    {
        var inputPlaces = winner.IncomingArcs
            .Select(a => a.Source as Place)
            .Where(p => p != null)
            .Cast<Place>();

        foreach (var place in inputPlaces)
        {
            var siblings = place.OutgoingArcs
                .Select(a => a.Target as Transition)
                .Where(t => t != null && t.Id != winner.Id && t is ITriggeredTransition)
                .Cast<Transition>();

            foreach (var sibling in siblings)
            {
                if (AwaitedMessage(instance, sibling) is { } m && !string.IsNullOrEmpty(m.CorrelationValue))
                    await _correlationStore.RemoveAsync(m.MessageType, m.CorrelationValue, ct);
                if (AwaitedDeadline(instance, sibling) is not null)
                    await _deadlineStore.RemoveAsync(instance.Id, sibling.Id, ct);
            }
        }
    }

    /// <summary>
    /// Find the enabled transition whose awaited message type and correlation value match the
    /// delivered message. Returns null if no matching wait is found (stale delivery). An unkeyed
    /// wait (empty correlation value) matches on message type alone.
    /// </summary>
    private static Transition? FindWaitingTransition(WorkflowInstance instance,
        string messageType, string correlationValue)
    {
        return instance.Workflow.GetEnabledTransitions(instance.Marking)
            .FirstOrDefault(t => AwaitedMessage(instance, t) is { } awaited
                && awaited.MessageType == messageType
                && (string.IsNullOrEmpty(awaited.CorrelationValue) || awaited.CorrelationValue == correlationValue));
    }

    // ─── Triggered-transition dispatch adapters ──────────────────────────────
    // The engine works with the formal Transition base; these adapters route firing decisions
    // to a transition's ITriggeredTransition behaviour when it has one, applying the default
    // (fire-when-enabled, no extra input, not a message wait) otherwise. This is the single
    // capability test per concern — there are no concrete-type checks elsewhere.

    /// <summary>Whether the engine may fire this transition now (default true for non-triggered kinds).</summary>
    private static bool CanAutoFire(WorkflowInstance instance, Transition transition)
        => transition is not ITriggeredTransition tt || tt.CanAutoFire(FiringContextFor(instance, transition));

    /// <summary>Fold any out-of-band input the transition carries into the merged token data (no-op otherwise).</summary>
    private static void AugmentInputData(WorkflowInstance instance, Transition transition, TokenData mergedInputData)
    {
        if (transition is ITriggeredTransition tt)
            tt.AugmentInputData(FiringContextFor(instance, transition), mergedInputData);
    }

    /// <summary>The correlated message this transition awaits (null if it is not a message wait).</summary>
    private static CorrelatedWait? AwaitedMessage(WorkflowInstance instance, Transition transition)
        => (transition as ITriggeredTransition)?.AwaitedMessage(RestingTokenData(instance, transition));

    /// <summary>The absolute deadline this transition awaits (null if it is not a deadline wait).</summary>
    private DateTimeOffset? AwaitedDeadline(WorkflowInstance instance, Transition transition)
        => (transition as ITriggeredTransition)?.AwaitedDeadline(
            RestingTokenData(instance, transition), _timeProvider.GetUtcNow());

    /// <summary>The firing context for a transition: the per-instance message payload, if any.</summary>
    private static ITransitionFiringContext FiringContextFor(WorkflowInstance instance, Transition transition)
        => new FiringContext(instance.GetPendingMessage(transition.Id));

    /// <summary>Data of the token resting on the transition's (single) occupied input place, or null.</summary>
    private static TokenData? RestingTokenData(WorkflowInstance instance, Transition transition)
    {
        var place = transition.IncomingArcs
            .Select(a => a.Source as Place)
            .FirstOrDefault(p => p != null && instance.Marking.CountAt(p) > 0);
        return place == null ? null : instance.Marking.TokensAt(place).FirstOrDefault()?.Data;
    }

    private sealed record FiringContext(TokenData? DeliveredData) : ITransitionFiringContext;

    /// <summary>
    /// Deliver a message to a parked workflow instance and resume execution.
    ///
    /// The engine resolves the waiting instance from the correlation store, reconstitutes it
    /// from the latest snapshot, merges the message payload into the waiting transition's input
    /// token, fires the transition (via the normal step machinery), then continues stepping to
    /// completion (or the next park/failure).
    ///
    /// Returns the resumed instance (in whatever terminal or Waiting status it reaches), or null
    /// if no instance is registered for the given (messageType, correlationValue) — which is the
    /// idempotent no-op for duplicate or stale deliveries.
    ///
    /// The <paramref name="workflow"/> definition must be structurally identical to the one that
    /// produced the snapshot. The host is responsible for maintaining a name → WorkflowNet registry.
    /// </summary>
    public async Task<WorkflowInstance?> Resume(
        WorkflowNet workflow,
        string messageType,
        string correlationValue,
        IReadOnlyDictionary<string, object>? payload = null,
        CancellationToken ct = default)
    {
        if (workflow == null) throw new ArgumentNullException(nameof(workflow));
        if (messageType == null) throw new ArgumentNullException(nameof(messageType));
        if (correlationValue == null) throw new ArgumentNullException(nameof(correlationValue));

        // 1. Resolve — quick check before acquiring the per-instance lock.
        var instanceId = await _correlationStore.ResolveAsync(messageType, correlationValue, ct);
        if (instanceId == null)
        {
            _logger.LogDebug("Resume: no instance waiting for ({MessageType}, {CorrelationValue})",
                messageType, correlationValue);
            return null;
        }

        // 2. Serialize per instance to prevent concurrent resumes from double-firing.
        var sem = _resumeLocks.GetOrAdd(instanceId, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(ct);
        try
        {
            // Re-check after acquiring the lock — a concurrent Resume may have consumed it.
            var checkId = await _correlationStore.ResolveAsync(messageType, correlationValue, ct);
            if (checkId == null) return null;

            // 3. Load snapshot and reconstitute.
            var snapshot = await _snapshotStore.LoadLatestAsync(instanceId, ct);
            if (snapshot == null)
            {
                _logger.LogWarning("Resume: no snapshot found for instance {InstanceId}; " +
                    "ensure a durable ISnapshotStore is configured", instanceId);
                return null;
            }

            var instance = RestartFromSnapshot(workflow, snapshot);

            // 4. Consume the registration before firing (idempotency: a later duplicate
            //    delivery finds nothing and no-ops, even if the fire below fails).
            await _correlationStore.RemoveAsync(messageType, correlationValue, ct);

            // 5. Guard: confirm the reconstituted marking still has the expected wait.
            var mt = FindWaitingTransition(instance, messageType, correlationValue);
            if (mt == null)
            {
                _logger.LogWarning(
                    "Resume: stale registration — no waiting transition for " +
                    "({MessageType}, {CorrelationValue}) in instance {InstanceId}",
                    messageType, correlationValue, instanceId);
                return null;
            }

            // 6. The message won any race on its place — drop sibling waits' registrations (e.g. a
            //    timed sibling's deadline) so a later trigger for them does not fire spuriously.
            await DeregisterSiblingWaitsAsync(instance, mt, ct);

            // 7. Stage the payload so TryReserveTransition merges it into the token data.
            var pendingData = new TokenData();
            if (payload != null)
                foreach (var kvp in payload)
                    pendingData.SetValue(kvp.Key, kvp.Value);
            instance.SetPendingMessage(mt.Id, pendingData);

            // 8. Record the resume in the event log.
            await AppendAsync(instance, new WorkflowResumedEvent
            {
                WorkflowInstanceId = instance.Id,
                WorkflowName = instance.Workflow.Name ?? string.Empty,
                MessageType = messageType,
                CorrelationValue = correlationValue
            });

            _logger.LogInformation(
                "Resuming workflow {InstanceId} for ({MessageType}, {CorrelationValue})",
                instanceId, messageType, correlationValue);

            // 9. Step: the pending message makes the MessageTransition eligible, so the first
            //    StepInstance call fires it normally (with full error-handling / recovery).
            instance.Status = WorkflowInstanceStatus.Running;
            await ExecuteToCompletion(instance);
            return instance;
        }
        finally
        {
            sem.Release();
        }
    }

    /// <summary>
    /// Fire the deadline of a parked timed wait and resume execution — the timed analogue of
    /// <see cref="Resume"/>, called by an external scheduler when a deadline elapses.
    ///
    /// The engine reconstitutes the instance from its latest snapshot, fires the timed transition
    /// (its timeout branch), and continues stepping. It is a no-op (returns null) if the deadline is
    /// no longer live — already fired, or the racing message already won (the registration was
    /// removed) — or if called before the deadline (a defensive guard against an early scheduler).
    ///
    /// The <paramref name="workflow"/> definition must be structurally identical to the one that
    /// produced the snapshot. The host is responsible for maintaining a name → WorkflowNet registry.
    /// </summary>
    public async Task<WorkflowInstance?> ExpireWait(
        WorkflowNet workflow,
        string instanceId,
        string transitionId,
        CancellationToken ct = default)
    {
        if (workflow == null) throw new ArgumentNullException(nameof(workflow));
        if (instanceId == null) throw new ArgumentNullException(nameof(instanceId));
        if (transitionId == null) throw new ArgumentNullException(nameof(transitionId));

        var sem = _resumeLocks.GetOrAdd(instanceId, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(ct);
        try
        {
            // The deadline registration is the authority on "this timeout is still live". If a
            // racing message already won, the message resume removed it → no-op.
            var due = await _deadlineStore.GetAsync(instanceId, transitionId, ct);
            if (due is null)
            {
                _logger.LogDebug("ExpireWait: no live deadline for {Instance}/{Transition}; ignoring",
                    instanceId, transitionId);
                return null;
            }

            // Defensive: never fire a timeout before its deadline, even if a scheduler asks early.
            if (_timeProvider.GetUtcNow() < due.Value)
            {
                _logger.LogWarning("ExpireWait for {Instance}/{Transition} called before its deadline ({Due}); ignoring",
                    instanceId, transitionId, due.Value);
                return null;
            }

            var snapshot = await _snapshotStore.LoadLatestAsync(instanceId, ct);
            if (snapshot == null)
            {
                _logger.LogWarning("ExpireWait: no snapshot found for instance {InstanceId}; " +
                    "ensure a durable ISnapshotStore is configured", instanceId);
                return null;
            }

            var instance = RestartFromSnapshot(workflow, snapshot);

            // Guard: the timed transition must still be an enabled wait in the reconstituted marking.
            var timed = instance.Workflow.GetEnabledTransitions(instance.Marking)
                .FirstOrDefault(t => t.Id == transitionId && t is ITriggeredTransition);
            if (timed == null)
            {
                _logger.LogWarning("ExpireWait: stale — transition {TransitionId} no longer waiting in {InstanceId}",
                    transitionId, instanceId);
                await _deadlineStore.RemoveAsync(instanceId, transitionId, ct);
                return null;
            }

            // The timeout won the race — drop the sibling message wait's correlation so a late
            // reply no-ops, and consume this deadline registration.
            await DeregisterSiblingWaitsAsync(instance, timed, ct);
            await _deadlineStore.RemoveAsync(instanceId, transitionId, ct);

            // Stage an (empty) trigger so the timed transition fires on the next step.
            instance.SetPendingMessage(transitionId, new TokenData());

            await AppendAsync(instance, new WaitTimedOutEvent
            {
                WorkflowInstanceId = instance.Id,
                WorkflowName = instance.Workflow.Name ?? string.Empty,
                TransitionId = transitionId,
                DueUtc = due.Value
            });

            _logger.LogInformation("Timeout fired for {Instance}/{Transition} (due {Due})",
                instanceId, transitionId, due.Value);

            instance.Status = WorkflowInstanceStatus.Running;
            await ExecuteToCompletion(instance);
            return instance;
        }
        finally
        {
            sem.Release();
        }
    }

    // ─── Helpers ────────────────────────────────────────────────────────────

    /// <summary>Append an event and record its assigned sequence number on the instance.</summary>
    private async Task AppendAsync(WorkflowInstance instance, WorkflowEvent evt)
    {
        var seq = await _log.AppendAsync(evt);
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
