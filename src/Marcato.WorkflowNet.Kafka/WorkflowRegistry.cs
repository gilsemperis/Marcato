using System;
using System.Collections.Concurrent;

namespace Marcato.WorkflowNet.Kafka;

/// <summary>
/// Host-side registry mapping workflow names to <see cref="WorkflowNet"/> definitions. Required
/// because the engine's <c>Resume</c> and <c>ExpireWait</c> take the workflow as a parameter, but
/// the inbox bridge / deadline poller only know the instance id at dispatch time. The instance's
/// snapshot carries the workflow name, which is looked up here.
/// </summary>
public interface IWorkflowRegistry
{
    /// <summary>Resolve a workflow by name. Throws if not registered.</summary>
    WorkflowNet Get(string workflowName);

    /// <summary>Try to resolve a workflow by name; returns null if not registered.</summary>
    WorkflowNet? TryGet(string workflowName);
}

/// <summary>
/// In-process workflow registry. The host registers definitions at startup. Thread-safe.
/// </summary>
public sealed class InMemoryWorkflowRegistry : IWorkflowRegistry
{
    private readonly ConcurrentDictionary<string, WorkflowNet> _byName =
        new(StringComparer.Ordinal);

    public InMemoryWorkflowRegistry Register(WorkflowNet workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        if (string.IsNullOrWhiteSpace(workflow.Name))
            throw new ArgumentException("Workflow must have a non-empty Name.", nameof(workflow));
        _byName[workflow.Name!] = workflow;
        return this;
    }

    public WorkflowNet Get(string workflowName) =>
        TryGet(workflowName) ?? throw new InvalidOperationException(
            $"No workflow registered under '{workflowName}'. " +
            "Call IWorkflowRegistry.Register at host startup for every workflow your app hosts.");

    public WorkflowNet? TryGet(string workflowName) =>
        _byName.TryGetValue(workflowName, out var wf) ? wf : null;
}
