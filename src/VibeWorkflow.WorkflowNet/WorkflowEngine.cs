using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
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

        instance.Log($"Workflow instance created: {id}");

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
    /// Fire one enabled transition. Returns true if a transition fired, false if the
    /// workflow is complete or has deadlocked.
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
            instance.Log("Workflow completed");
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
            instance.Log($"ERROR: {deadlock.Message}");
            return false;
        }

        var transition = enabledTransitions.First();
        return await ExecuteTransition(instance, transition);
    }

    /// <summary>
    /// Run the workflow to completion (or failure), snapshotting according to policy.
    /// </summary>
    public async Task<WorkflowInstance> ExecuteToCompletion(WorkflowInstance instance, int maxSteps = 1000)
    {
        if (instance == null) throw new ArgumentNullException(nameof(instance));

        int stepsExecuted = 0;
        int stepsSinceSnapshot = 0;
        long lastEventSequence = 0;

        while (stepsExecuted < maxSteps && !instance.IsComplete)
        {
            try
            {
                var stepped = await StepInstance(instance);
                if (!stepped) break;

                stepsExecuted++;
                stepsSinceSnapshot++;

                if (_snapshotPolicy.ShouldSnapshot(instance, stepsSinceSnapshot))
                {
                    var snapshot = SnapshotHelper.Capture(instance, lastEventSequence);
                    await _snapshotStore.SaveAsync(snapshot);
                    stepsSinceSnapshot = 0;
                }
            }
            catch (Exception ex)
            {
                instance.Status = WorkflowInstanceStatus.Failed;
                instance.Error = ex;
                instance.Log($"ERROR: {ex.Message}");

                await _eventStore.AppendAsync(new WorkflowFailedEvent
                {
                    WorkflowInstanceId = instance.Id,
                    WorkflowName = instance.Workflow.Name ?? string.Empty,
                    ErrorMessage = ex.Message,
                    ErrorType = ex.GetType().Name
                });
                break;
            }
        }

        if (stepsExecuted >= maxSteps && !instance.IsComplete)
            instance.Log($"Max steps ({maxSteps}) reached before completion");

        if (instance.Status == WorkflowInstanceStatus.Running && instance.IsComplete)
        {
            instance.Status = WorkflowInstanceStatus.Completed;
            instance.CompletedAt = DateTime.UtcNow;
            instance.Log("Workflow completed");

            await _eventStore.AppendAsync(new WorkflowCompletedEvent
            {
                WorkflowInstanceId = instance.Id,
                WorkflowName = instance.Workflow.Name ?? string.Empty
            });
        }

        return instance;
    }

    private async Task<bool> ExecuteTransition(WorkflowInstance instance, Transition transition)
    {
        var activity = instance.Workflow.GetTransitionActivity(transition.Id);
        if (activity == null)
        {
            instance.Log($"ERROR: No activity registered for transition {transition.Id}");
            return false;
        }

        // ===== VAN DER AALST TRANSITION ENABLING (Definition 1, Section 3.1) =====
        var incomingArcs = transition.IncomingArcs.ToList();
        if (!incomingArcs.Any())
        {
            instance.Log($"Transition {transition.Id} has no input arcs");
            return false;
        }

        var inputSlots = new List<(Arc Arc, Place Place, List<PetriNet.Token> Tokens)>();
        foreach (var arc in incomingArcs)
        {
            if (arc.Source is not Place inputPlace)
            {
                instance.Log($"Transition {transition.Id} has incoming arc from non-place: {arc.Source.Id}");
                return false;
            }

            if (arc is InhibitorArc)
            {
                inputSlots.Add((arc, inputPlace, new List<PetriNet.Token>()));
                continue;
            }

            if (!arc.CanTransfer(inputPlace))
            {
                instance.Log($"Input place {inputPlace.Id} does not satisfy arc requirements for {transition.Id}");
                return false;
            }

            var tokenCount = arc.Weight;
            var selectedTokens = inputPlace.Tokens.Take(tokenCount).ToList();
            if (selectedTokens.Count < tokenCount)
            {
                instance.Log($"Input place {inputPlace.Id} lacks required tokens for {transition.Id}");
                return false;
            }

            inputSlots.Add((arc, inputPlace, selectedTokens));
        }

        // ===== VAN DER AALST GUARD CONDITIONS =====
        var mergedInputData = MergeInputData(inputSlots.SelectMany(s => s.Tokens));
        var contextData = ToDictionary(mergedInputData);
        if (!transition.Guard(contextData))
        {
            instance.Log($"Transition guard evaluated false: {transition.Id}");
            return false;
        }

        var inputToken = new PetriNet.Token();
        foreach (var key in mergedInputData.Keys)
            inputToken.Data.SetValue(key, mergedInputData.GetValue<object>(key));

        var context = new ActivityContext(
            instance.Id,
            instance.Workflow.Name,
            instance.Variables,
            _serviceProvider,
            instance.ExecutionLog);

        var tokenAdapter = new TokenAdapter(inputToken);
        var inputDataSnapshot = ToDictionary(mergedInputData);

        // Publish TransitionStarted before executing — on recovery a started-but-not-completed
        // transition identifies the crash point and is safe to re-fire (activities are idempotent).
        await _eventStore.AppendAsync(new TransitionStartedEvent
        {
            WorkflowInstanceId = instance.Id,
            WorkflowName = instance.Workflow.Name ?? string.Empty,
            TransitionId = transition.Id,
            ActivityId = activity.Id,
            ActivityType = activity.ActivityType,
            InputData = inputDataSnapshot
        });

        instance.Log($"Executing activity: {activity.Id}");

        var startedAt = DateTime.UtcNow;
        TokenData resultData;

        try
        {
            // ===== ACTIVITY EXECUTION =====
            // Activities receive context and token as parameters — no instance state is mutated.
            resultData = await activity.Execute(context, tokenAdapter)
                ?? throw new InvalidOperationException(
                    $"Activity '{activity.Id}' ({activity.ActivityType}) returned null from Execute(). " +
                    "Activities must return a non-null TokenData instance.");
        }
        catch (Exception ex)
        {
            var duration = DateTime.UtcNow - startedAt;
            instance.Log($"ERROR executing transition {transition.Id}: {ex.Message}");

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

        // ===== VAN DER AALST TRANSITION FIRING — token consumption =====
        foreach (var slot in inputSlots)
        {
            if (slot.Arc is NormalArc)
            {
                foreach (var token in slot.Tokens)
                    slot.Place.RemoveToken(token);
            }
            else if (slot.Arc is ResetArc)
            {
                slot.Place.Clear();
            }
            // ReadArc and InhibitorArc do not consume tokens
        }

        // ===== VAN DER AALST TRANSITION FIRING — token production =====
        var outgoingArcs = transition.OutgoingArcs.ToList();
        if (outgoingArcs.Any())
        {
            foreach (var arc in outgoingArcs)
            {
                if (!arc.Evaluate(ToDictionary(resultData)))
                    continue;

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

        var completedAt = DateTime.UtcNow;
        var outputDataSnapshot = ToDictionary(resultData);

        await _eventStore.AppendAsync(new TransitionCompletedEvent
        {
            WorkflowInstanceId = instance.Id,
            WorkflowName = instance.Workflow.Name ?? string.Empty,
            TransitionId = transition.Id,
            ActivityId = activity.Id,
            ActivityType = activity.ActivityType,
            OutputData = outputDataSnapshot,
            Duration = completedAt - startedAt
        });

        instance.Log($"Activity completed: {activity.Id}");
        return true;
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
