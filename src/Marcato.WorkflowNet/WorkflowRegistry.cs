using System;
using System.Collections.Concurrent;

namespace Marcato.WorkflowNet;

/// <summary>
/// Registry mapping workflow names to <see cref="WorkflowNet"/> definitions. Used wherever a
/// workflow must be resolved by name rather than held directly: the Kafka inbox bridge / deadline
/// poller resolve the definition for a snapshot's workflow name, and the serialization loader
/// resolves a <c>subWorkflow:</c> reference to its child net.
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
