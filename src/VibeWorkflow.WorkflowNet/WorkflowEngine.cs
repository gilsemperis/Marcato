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
    // Guards Place.AddToken during concurrent token production
    private readonly object _tokenLock = new();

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
        var runtimeWorkflow = CloneWorkflowForInstance(workflow);

        var instance = new WorkflowInstance(id, runtimeWorkflow)
        {
            Status = WorkflowInstanceStatus.Pending
        };

        if (initialData != null)
        {
            foreach (var kvp in initialData)
                instance.Variables[kvp.Key] = kvp.Value;
        }

        var sourcePlace = runtimeWorkflow.SourcePlace;
        if (sourcePlace != null)
        {
            var token = new PetriNet.Token();
            if (initialData != null)
            {
                foreach (var kvp in initialData)
                    token.Data.SetValue(kvp.Key, kvp.Value);
            }
            sourcePlace.AddToken(token);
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

        var enabledTransitions = instance.Workflow.GetEnabledTransitions().ToList();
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
            await Task.WhenAll(tasks);
        }
        catch
        {
            // TransitionFailedEvent already published inside each failing task.
            var firstEx = tasks
                .Where(t => t.IsFaulted)
                .Select(t => t.Exception?.InnerExceptions.FirstOrDefault())
                .FirstOrDefault(e => e != null);

            instance.Status = WorkflowInstanceStatus.Failed;
            instance.Error = firstEx;

            await _eventStore.AppendAsync(new WorkflowFailedEvent
            {
                WorkflowInstanceId = instance.Id,
                WorkflowName = instance.Workflow.Name ?? string.Empty,
                ErrorMessage = firstEx?.Message ?? "Unknown error",
                ErrorType = firstEx?.GetType().Name ?? "Exception"
            });
            return false;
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
        long lastEventSequence = 0;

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
                var snapshot = SnapshotHelper.Capture(instance, lastEventSequence);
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

            await _eventStore.AppendAsync(new WorkflowCompletedEvent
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

            if (!arc.CanTransfer(inputPlace))
            {
                _logger.LogDebug("Input place {PlaceId} does not satisfy arc requirements for {TransitionId}", inputPlace.Id, transition.Id);
                return null;
            }

            var tokenCount = arc.Weight;
            var selectedTokens = inputPlace.Tokens.Take(tokenCount).ToList();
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
                foreach (var token in tokens) place.RemoveToken(token);
            }
            else if (arc is ResetArc)
            {
                place.Clear();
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
        await _eventStore.AppendAsync(new TransitionStartedEvent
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

            await _eventStore.AppendAsync(new TransitionFailedEvent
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
            throw;
        }

        // ===== VAN DER AALST TRANSITION FIRING — token production =====
        // Lock guards against concurrent writes to shared Place lists from parallel tasks.
        // In well-formed WF-nets each transition's output places are exclusive within a round,
        // so contention is minimal in practice.
        var outgoingArcs = transition.OutgoingArcs.ToList();
        if (outgoingArcs.Any())
        {
            lock (_tokenLock)
            {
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
                            outputPlace.AddToken(outputToken);
                        }
                    }
                }
            }
        }

        var completedAt = DateTime.UtcNow;
        await _eventStore.AppendAsync(new TransitionCompletedEvent
        {
            WorkflowInstanceId = instance.Id,
            WorkflowName = instance.Workflow.Name ?? string.Empty,
            TransitionId = transition.Id,
            ActivityId = activity.Id,
            ActivityType = activity.ActivityType,
            OutputData = ToDictionary(resultData),
            Duration = completedAt - startedAt
        });

        _logger.LogDebug("Activity completed: {ActivityId}", activity.Id);
    }

    // ─── Helpers ────────────────────────────────────────────────────────────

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

    // ─── Workflow cloning ────────────────────────────────────────────────────

    private static WorkflowNet CloneWorkflowForInstance(WorkflowNet source)
    {
        var clone = new WorkflowNet { Id = source.Id, Name = source.Name };
        var nodeMap = new Dictionary<Node, Node>();

        foreach (var place in source.Places)
        {
            Place clonedPlace = place switch
            {
                SourcePlace => clone.AddPlace<SourcePlace>(place.Id),
                SinkPlace => clone.AddPlace<SinkPlace>(place.Id),
                ImplicitPlace => clone.AddPlace<ImplicitPlace>(place.Id),
                _ => clone.AddPlace<NormalPlace>(place.Id)
            };

            clonedPlace.Name = place.Name;
            clonedPlace.Capacity = place.Capacity;

            if (place is ImplicitPlace srcImplicit && clonedPlace is ImplicitPlace tgtImplicit)
                tgtImplicit.PatternContext = srcImplicit.PatternContext;

            nodeMap[place] = clonedPlace;
        }

        foreach (var transition in source.Transitions)
        {
            Transition clonedTransition = transition switch
            {
                AutomaticTransition => clone.AddTransition<AutomaticTransition>(transition.Id),
                ManualTransition => clone.AddTransition<ManualTransition>(transition.Id),
                TimedTransition => clone.AddTransition<TimedTransition>(transition.Id),
                MessageTransition => clone.AddTransition<MessageTransition>(transition.Id),
                SubWorkflowTransition => clone.AddTransition<SubWorkflowTransition>(transition.Id),
                _ => clone.AddTransition<AutomaticTransition>(transition.Id)
            };

            clonedTransition.Name = transition.Name;
            clonedTransition.Timeout = transition.Timeout;

            if (transition is AutomaticTransition srcAuto && clonedTransition is AutomaticTransition tgtAuto)
                tgtAuto.AutoExecute = srcAuto.AutoExecute;
            else if (transition is ManualTransition srcManual && clonedTransition is ManualTransition tgtManual)
                tgtManual.RequiredRole = srcManual.RequiredRole;
            else if (transition is TimedTransition srcTimed && clonedTransition is TimedTransition tgtTimed)
            {
                tgtTimed.Delay = srcTimed.Delay;
                tgtTimed.ScheduledTime = srcTimed.ScheduledTime;
            }
            else if (transition is MessageTransition srcMsg && clonedTransition is MessageTransition tgtMsg)
            {
                tgtMsg.MessageType = srcMsg.MessageType;
                tgtMsg.CorrelationKey = srcMsg.CorrelationKey;
            }
            else if (transition is SubWorkflowTransition srcSub && clonedTransition is SubWorkflowTransition tgtSub)
            {
                tgtSub.SubWorkflowId = srcSub.SubWorkflowId;
                tgtSub.WaitForCompletion = srcSub.WaitForCompletion;
            }

            nodeMap[transition] = clonedTransition;
        }

        foreach (var arc in source.Arcs)
        {
            var clonedSource = nodeMap[arc.Source];
            var clonedTarget = nodeMap[arc.Target];

            Arc clonedArc = arc switch
            {
                InhibitorArc => clone.AddArc<InhibitorArc>(clonedSource, clonedTarget, arc.Weight),
                ResetArc => clone.AddArc<ResetArc>(clonedSource, clonedTarget, arc.Weight),
                ReadArc => clone.AddArc<ReadArc>(clonedSource, clonedTarget, arc.Weight),
                _ => clone.AddArc<NormalArc>(clonedSource, clonedTarget, arc.Weight)
            };

            clonedArc.Guard = arc.Guard;

            if (arc is InhibitorArc srcInhibitor && clonedArc is InhibitorArc tgtInhibitor)
                tgtInhibitor.InhibitorThreshold = srcInhibitor.InhibitorThreshold;
            else if (arc is ResetArc srcReset && clonedArc is ResetArc tgtReset)
                tgtReset.PreserveTokenData = srcReset.PreserveTokenData;
            else if (arc is ReadArc srcRead && clonedArc is ReadArc tgtRead)
                tgtRead.CreateCopy = srcRead.CreateCopy;
        }

        // Activities are stateless — share references directly from the definition.
        foreach (var transition in source.Transitions)
        {
            var activity = source.GetTransitionActivity(transition.Id);
            if (activity != null)
                clone.RegisterTransitionActivity(transition.Id, activity);
        }

        return clone;
    }
}

/// <summary>Default service provider that returns null for all services.</summary>
internal class DefaultServiceProvider : IServiceProvider
{
    public object? GetService(Type serviceType) => null;
}
