using System;

namespace VibeWorkflow.WorkflowNet;

/// <summary>
/// Describes the unhandled activity failure that triggered compensation.
/// Passed to each <see cref="Activity.Compensate"/> call so a compensator can adapt
/// its undo to the cause (for example, skip work that the failure already prevented).
/// </summary>
public sealed record WorkflowError
{
    public required string WorkflowInstanceId { get; init; }

    /// <summary>Transition whose activity threw.</summary>
    public required string FailedTransitionId { get; init; }

    /// <summary>Id of the activity that threw.</summary>
    public required string FailedActivityId { get; init; }

    /// <summary>Runtime type name of the activity that threw.</summary>
    public required string FailedActivityType { get; init; }

    /// <summary>The original exception thrown by the failing activity.</summary>
    public required Exception Exception { get; init; }
}

/// <summary>
/// Thrown by the engine when an activity's Execute() fails, carrying the identity of the
/// failing transition so the failure can be turned into a <see cref="WorkflowError"/>.
/// The original activity exception is preserved as <see cref="Exception.InnerException"/>.
/// </summary>
public sealed class ActivityFailureException : Exception
{
    public string TransitionId { get; }
    public string ActivityId { get; }
    public string ActivityType { get; }

    public ActivityFailureException(string transitionId, string activityId, string activityType, Exception inner)
        : base(inner.Message, inner)
    {
        TransitionId = transitionId;
        ActivityId = activityId;
        ActivityType = activityType;
    }
}
