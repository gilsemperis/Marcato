using System;

namespace VibeWorkflow.WorkflowNet;

/// <summary>
/// Base class for workflow activities
/// Each activity represents a unit of work in a workflow
/// </summary>
public abstract class Activity
{
    /// <summary>
    /// Unique identifier for this activity (defaults to class name)
    /// </summary>
    public virtual string Id => GetType().Name;

    /// <summary>
    /// Display name for this activity
    /// </summary>
    public virtual string? DisplayName => null;
}
