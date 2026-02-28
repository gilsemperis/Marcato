using System;
using System.Collections.Generic;

namespace VibeWorkflow.WorkflowNet;

/// <summary>
/// Represents a runtime instance of a workflow
/// </summary>
public class WorkflowInstance
{
    /// <summary>
    /// Unique identifier for this workflow instance
    /// </summary>
    public string Id { get; init; }

    /// <summary>
    /// The workflow definition this instance executes
    /// </summary>
    public WorkflowNet Workflow { get; init; }

    /// <summary>
    /// Shared variables accessible to all activities in this workflow
    /// </summary>
    public IDictionary<string, object> Variables { get; }

    /// <summary>
    /// Execution log entries (for debugging and inspection)
    /// </summary>
    public IList<string> ExecutionLog { get; }

    /// <summary>
    /// Current status of the workflow instance
    /// </summary>
    public WorkflowInstanceStatus Status { get; set; }

    /// <summary>
    /// When the instance was created
    /// </summary>
    public DateTime CreatedAt { get; init; }

    /// <summary>
    /// When the instance completed (null if still running)
    /// </summary>
    public DateTime? CompletedAt { get; set; }

    /// <summary>
    /// If an error occurred, the exception details
    /// </summary>
    public Exception? Error { get; set; }

    public WorkflowInstance(string id, WorkflowNet workflow)
    {
        Id = id;
        Workflow = workflow ?? throw new ArgumentNullException(nameof(workflow));
        Variables = new Dictionary<string, object>();
        ExecutionLog = new List<string>();
        Status = WorkflowInstanceStatus.Pending;
        CreatedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Check if the workflow instance has completed (token reached sink place)
    /// </summary>
    public bool IsComplete
    {
        get
        {
            var sinkPlace = Workflow.SinkPlace;
            return sinkPlace != null && sinkPlace.TokenCount > 0;
        }
    }

    /// <summary>
    /// Log a message to the execution log
    /// </summary>
    public void Log(string message)
    {
        var timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff");
        ExecutionLog.Add($"[{timestamp}] {message}");
    }
}

/// <summary>
/// Status of a workflow instance
/// </summary>
public enum WorkflowInstanceStatus
{
    /// <summary>
    /// Instance created but not yet started
    /// </summary>
    Pending,

    /// <summary>
    /// Instance is currently executing
    /// </summary>
    Running,

    /// <summary>
    /// Instance completed successfully
    /// </summary>
    Completed,

    /// <summary>
    /// Instance encountered an error
    /// </summary>
    Failed,

    /// <summary>
    /// Instance was cancelled
    /// </summary>
    Cancelled
}
