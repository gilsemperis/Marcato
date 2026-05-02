using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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
///    This engine extends the definition with:
///    - Multi-input slot collection: ALL input arcs must be satisfied
///    - Guard conditions: Transition-level and arc-level boolean predicates
/// 
/// 2. Transition Firing (van der Aalst Definition 1):
///    When enabled, a transition fires by:
///    - Consuming tokens from input places (according to arc type semantics)
///    - Executing the associated activity (which transforms token data)
///    - Producing tokens in output places
/// 
/// 3. Token Data (van der Aalst Colored Petri Nets):
///    Tokens carry arbitrary data (TokenData) representing workflow attributes.
///    This enables routing decisions and data flow through workflow activities.
/// 
/// 4. Arc Semantics:
///    - NormalArc: Standard Petri net (consume and produce)
///    - ResetArc: Clear all tokens from input place
///    - ReadArc: Test without consuming
///    - InhibitorArc: Require place to be empty
/// 
/// 5. Routing Constructs (van der Aalst Section 4.2):
///    - AND-split: Duplicate token to parallel branches (via arc weight)
///    - AND-join: Synchronize parallel branches (via multi-input slot collection)
///    - XOR-split: Route based on guard conditions (output arc guards)
///    - XOR-join: Merge alternative branches (standard Petri net OR-join)
///    - End: Complete workflow (token to sink place)
/// 
/// Extension - Activity Context Injection:
/// VibeWorkflow extends van der Aalst's formalism by injecting IActivityContext into activities.
/// This provides access to workflow variables, execution log, and service provider at runtime.
/// 
/// Design: Activities are decoupled from Petri net structure via transition-activity mapping.
/// </summary>
public class WorkflowEngine
{
    private readonly IServiceProvider _serviceProvider;

    public WorkflowEngine(IServiceProvider? serviceProvider = null)
    {
        _serviceProvider = serviceProvider ?? new DefaultServiceProvider();
    }

    /// <summary>
    /// Create a new workflow instance and initialize with token
    /// </summary>
    public WorkflowInstance CreateInstance(WorkflowNet workflow, string? instanceId = null, IDictionary<string, object>? initialData = null)
    {
        if (workflow == null)
            throw new ArgumentNullException(nameof(workflow));

        if (!workflow.IsWorkflowNet())
            throw new InvalidOperationException("Provided net is not a valid workflow net");

        var id = instanceId ?? Guid.NewGuid().ToString();

        // Runtime state must be instance-owned. Clone the workflow graph so token marking
        // mutations cannot affect the shared workflow definition or other instances.
        var runtimeWorkflow = CloneWorkflowForInstance(workflow);

        var instance = new WorkflowInstance(id, runtimeWorkflow)
        {
            Status = WorkflowInstanceStatus.Pending
        };

        // Copy initial data to workflow variables
        if (initialData != null)
        {
            foreach (var kvp in initialData)
            {
                instance.Variables[kvp.Key] = kvp.Value;
            }
        }

        // Put initial token in source place
        var sourcePlace = runtimeWorkflow.SourcePlace;
        if (sourcePlace != null)
        {
            var token = new PetriNet.Token();
            if (initialData != null)
            {
                foreach (var kvp in initialData)
                {
                    token.Data.SetValue(kvp.Key, kvp.Value);
                }
            }
            sourcePlace.AddToken(token);
        }

        instance.Log($"Workflow instance created: {id}");
        return instance;
    }

    /// <summary>
    /// Execute a single step of the workflow (fire one transition with its activity)
    /// </summary>
    public async Task<bool> StepInstance(WorkflowInstance instance)
    {
        if (instance == null)
            throw new ArgumentNullException(nameof(instance));

        if (instance.Status != WorkflowInstanceStatus.Pending && instance.Status != WorkflowInstanceStatus.Running)
            throw new InvalidOperationException($"Cannot step instance in {instance.Status} status");

        if (instance.IsComplete)
        {
            instance.Status = WorkflowInstanceStatus.Completed;
            instance.CompletedAt = DateTime.UtcNow;
            instance.Log("Workflow completed");
            return false;
        }

        instance.Status = WorkflowInstanceStatus.Running;

        // Find enabled transitions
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

        // Execute the first enabled transition
        var transition = enabledTransitions.First();
        return await ExecuteTransition(instance, transition);
    }

    /// <summary>
    /// Execute the workflow to completion
    /// </summary>
    public async Task<WorkflowInstance> ExecuteToCompletion(WorkflowInstance instance, int maxSteps = 1000)
    {
        if (instance == null)
            throw new ArgumentNullException(nameof(instance));

        int stepsExecuted = 0;

        while (stepsExecuted < maxSteps && !instance.IsComplete)
        {
            try
            {
                var stepped = await StepInstance(instance);
                if (!stepped)
                    break;

                stepsExecuted++;
            }
            catch (Exception ex)
            {
                instance.Status = WorkflowInstanceStatus.Failed;
                instance.Error = ex;
                instance.Log($"ERROR: {ex.Message}");
                break;
            }
        }

        if (stepsExecuted >= maxSteps && !instance.IsComplete)
        {
            instance.Log($"Max steps ({maxSteps}) reached before completion");
        }

        if (instance.Status == WorkflowInstanceStatus.Running && instance.IsComplete)
        {
            instance.Status = WorkflowInstanceStatus.Completed;
            instance.CompletedAt = DateTime.UtcNow;
            instance.Log("Workflow completed");
        }

        return instance;
    }

    private async Task<bool> ExecuteTransition(WorkflowInstance instance, Transition transition)
    {
        try
        {
            // Get activity for this transition from the workflow net
            // Activities are registered during workflow construction in ActivityWorkflowBuilder
            var activity = instance.Workflow.GetTransitionActivity(transition.Id);
            
            if (activity == null)
            {
                instance.Log($"ERROR: No activity registered for transition {transition.Id}");
                return false;
            }

            // ===== VAN DER AALST TRANSITION ENABLING (Definition 1, Section 3.1) =====
            // "A transition t is said to be enabled if each input place p of t contains at least one token"
            // 
            // Implementation: Collect input token slots (one slot per input place/arc).
            // A slot is "satisfied" when the input place has sufficient tokens for the arc weight.
            // Transition is enabled only when ALL input slots are satisfied.
            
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
                    // Inhibitor Arc Extension: Transition can fire only if place is EMPTY
                    // InhibitorArc.CanTransfer() returns true only when place has zero tokens
                    // Participates in enablement check but does not provide tokens to transition
                    inputSlots.Add((arc, inputPlace, new List<PetriNet.Token>()));
                    continue;
                }

                // Check arc-specific enablement requirements (weight-based, special arc types)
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

            // ===== VAN DER AALST GUARD CONDITIONS (Colored Petri Nets, Section 3.3) =====
            // "Preconditions which take the colors of tokens to be consumed into account"
            // 
            // Implementation: Merge all input token data and evaluate transition guard.
            // Guard is a boolean function over the merged input token values.
            
            var mergedInputData = MergeInputData(inputSlots.SelectMany(s => s.Tokens));

            var contextData = ToDictionary(mergedInputData);
            if (!transition.Guard(contextData))
            {
                instance.Log($"Transition guard evaluated false: {transition.Id}");
                return false;
            }

            var inputToken = new PetriNet.Token();
            foreach (var key in mergedInputData.Keys)
            {
                inputToken.Data.SetValue(key, mergedInputData.GetValue<object>(key));
            }
            
            // Create activity context
            var context = new ActivityContext(
                instance.Id,
                instance.Workflow.Name,
                instance.Variables,
                _serviceProvider,
                instance.ExecutionLog
            );

            // Inject context and token into activity
            activity.Context = context;
            activity.IncomingToken = new TokenAdapter(inputToken);

            instance.Log($"Executing activity: {activity.Id}");

            // Execute activity - this maps to the transition function in colored Petri nets
            // Activity.Execute() receives injected context and incoming token, returns updated TokenData
            var resultData = await activity.Execute();

            // ===== VAN DER AALST TRANSITION FIRING (Definition 1, Section 3.1) =====
            // "If transition t fires, then t consumes one token from each input place p of t"
            // 
            // Implementation: Remove tokens according to arc semantics
            // - NormalArc: Consume token(s) per arc weight
            // - ResetArc: Clear all tokens from the place (not just consumed ones)
            // - ReadArc: Do not consume (observation arc)
            // - InhibitorArc: Do not consume (already verified empty)
            
            foreach (var slot in inputSlots)
            {
                if (slot.Arc is NormalArc)
                {
                    // Standard case: remove the tokens involved in this firing
                    foreach (var token in slot.Tokens)
                    {
                        slot.Place.RemoveToken(token);
                    }
                }
                else if (slot.Arc is ResetArc)
                {
                    // Reset arc extension: clear all tokens from place (used for cleanup)
                    slot.Place.Clear();
                }
                // ReadArc and InhibitorArc do not consume tokens
            }

            // ===== VAN DER AALST TOKEN PRODUCTION (Definition 1, Section 3.1) =====
            // "and produces one token in each output place p of t"
            // 
            // Implementation: Create new token(s) per arc weight for each output place
            // Each output arc can have a weight > 1 (e.g., AND-split produces multiple tokens)
            // Output arc guards determine routing (XOR-split) or filtering
            
            var outgoingArcs = transition.OutgoingArcs.ToList();
            if (outgoingArcs.Any())
            {
                foreach (var arc in outgoingArcs)
                {
                    // Output arc guard: determines if this arc participates in token routing
                    // This extends van der Aalst colored Petri nets with explicit output guards
                    if (!arc.Evaluate(ToDictionary(resultData)))
                    {
                        continue;
                    }

                    var outputPlace = arc.Target as Place;
                    if (outputPlace != null)
                    {
                        // Create new token(s) per arc weight
                        // Important: Each token is NEW (different instance)
                        // This prevents token aliasing in parallel flows (AND-split)
                        for (int i = 0; i < arc.Weight; i++)
                        {
                            var outputToken = new PetriNet.Token();
                            // Copy result data to output token
                            foreach (var key in resultData.Keys)
                            {
                                outputToken.Data.SetValue(key, resultData.GetValue<object>(key));
                            }
                            outputPlace.AddToken(outputToken);
                        }
                    }
                }
            }

            instance.Log($"Activity completed: {activity.Id}");
            return true;
        }
        catch (Exception ex)
        {
            instance.Log($"ERROR executing transition {transition.Id}: {ex.Message}");
            throw;
        }
    }

    private static TokenData MergeInputData(IEnumerable<PetriNet.Token> inputTokens)
    {
        var merged = new TokenData();
        foreach (var token in inputTokens)
        {
            foreach (var key in token.Data.Keys)
            {
                var incoming = token.Data.GetValue<object>(key);
                if (!merged.TryGetValue<object>(key, out var existing))
                {
                    merged.SetValue(key, incoming);
                    continue;
                }

                merged.SetValue(key, ResolveMergeConflict(existing, incoming));
            }
        }

        return merged;
    }

    private static object ResolveMergeConflict(object existing, object incoming)
    {
        if (Equals(existing, incoming))
        {
            return existing;
        }

        // Prefer non-default values when merging parallel branch tokens.
        // This preserves branch updates when the other branch carries unchanged defaults.
        var existingIsDefault = IsDefaultValue(existing);
        var incomingIsDefault = IsDefaultValue(incoming);

        if (existingIsDefault && !incomingIsDefault)
        {
            return incoming;
        }

        if (!existingIsDefault && incomingIsDefault)
        {
            return existing;
        }

        // Fall back to incoming value when both are non-default and differ.
        return incoming;
    }

    private static bool IsDefaultValue(object value)
    {
        if (value == null)
        {
            return true;
        }

        var type = value.GetType();
        if (!type.IsValueType)
        {
            return false;
        }

        var defaultValue = Activator.CreateInstance(type);
        return Equals(value, defaultValue);
    }

    private static Dictionary<string, object> ToDictionary(TokenData tokenData)
    {
        var dict = new Dictionary<string, object>();
        foreach (var key in tokenData.Keys)
        {
            dict[key] = tokenData.GetValue<object>(key);
        }

        return dict;
    }

    private static WorkflowNet CloneWorkflowForInstance(WorkflowNet source)
    {
        var clone = new WorkflowNet
        {
            Id = source.Id,
            Name = source.Name
        };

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

            if (place is ImplicitPlace sourceImplicit && clonedPlace is ImplicitPlace targetImplicit)
            {
                targetImplicit.PatternContext = sourceImplicit.PatternContext;
            }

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

            if (transition is AutomaticTransition sourceAuto && clonedTransition is AutomaticTransition targetAuto)
            {
                targetAuto.AutoExecute = sourceAuto.AutoExecute;
            }
            else if (transition is ManualTransition sourceManual && clonedTransition is ManualTransition targetManual)
            {
                targetManual.RequiredRole = sourceManual.RequiredRole;
            }
            else if (transition is TimedTransition sourceTimed && clonedTransition is TimedTransition targetTimed)
            {
                targetTimed.Delay = sourceTimed.Delay;
                targetTimed.ScheduledTime = sourceTimed.ScheduledTime;
            }
            else if (transition is MessageTransition sourceMessage && clonedTransition is MessageTransition targetMessage)
            {
                targetMessage.MessageType = sourceMessage.MessageType;
                targetMessage.CorrelationKey = sourceMessage.CorrelationKey;
            }
            else if (transition is SubWorkflowTransition sourceSub && clonedTransition is SubWorkflowTransition targetSub)
            {
                targetSub.SubWorkflowId = sourceSub.SubWorkflowId;
                targetSub.WaitForCompletion = sourceSub.WaitForCompletion;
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

            clonedArc.Condition = arc.Condition;
            clonedArc.Guard = arc.Guard;

            if (arc is InhibitorArc sourceInhibitor && clonedArc is InhibitorArc targetInhibitor)
            {
                targetInhibitor.InhibitorThreshold = sourceInhibitor.InhibitorThreshold;
            }
            else if (arc is ResetArc sourceReset && clonedArc is ResetArc targetReset)
            {
                targetReset.PreserveTokenData = sourceReset.PreserveTokenData;
            }
            else if (arc is ReadArc sourceRead && clonedArc is ReadArc targetRead)
            {
                targetRead.CreateCopy = sourceRead.CreateCopy;
            }
        }

        foreach (var transition in source.Transitions)
        {
            var activity = source.GetTransitionActivity(transition.Id);
            if (activity == null)
            {
                continue;
            }

            var activityClone = CloneActivity(activity);
            clone.RegisterTransitionActivity(transition.Id, activityClone);
        }

        return clone;
    }

    private static Activity CloneActivity(Activity source)
    {
        var memberwiseClone = typeof(object)
            .GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Unable to access MemberwiseClone for activity cloning");

        var clone = (Activity)(memberwiseClone.Invoke(source, null)
            ?? throw new InvalidOperationException($"Unable to clone activity instance of type {source.GetType().Name}"));

        // Clear runtime-injected fields on the clone. They are set during execution.
        clone.Context = null;
        clone.IncomingToken = null;
        return clone;
    }
}

/// <summary>
/// Default service provider that returns null for all services
/// </summary>
internal class DefaultServiceProvider : IServiceProvider
{
    public object? GetService(Type serviceType) => null;
}

