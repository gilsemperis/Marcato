using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Marcato.PetriNet;

namespace Marcato.WorkflowNet;

/// <summary>
/// Represents a runtime instance of a workflow.
///
/// An instance pairs the shared, immutable workflow definition with its own
/// <see cref="PetriNet.Marking"/> — the per-instance token distribution. The definition
/// is never mutated, so many concurrent instances can run against the same one.
/// </summary>
public class WorkflowInstance
{
    /// <summary>
    /// Unique identifier for this workflow instance
    /// </summary>
    public string Id { get; init; }

    /// <summary>
    /// The shared workflow definition this instance executes (never mutated).
    /// </summary>
    public WorkflowNet Workflow { get; init; }

    /// <summary>
    /// This instance's token distribution — the entire mutable execution state.
    /// </summary>
    public Marking Marking { get; init; }

    /// <summary>
    /// Shared variables accessible to all activities in this workflow
    /// </summary>
    public IDictionary<string, object> Variables { get; }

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

    private readonly object _seqLock = new();
    private long _lastEventSequence;

    /// <summary>
    /// Sequence number of the most recent event appended for this instance.
    /// A snapshot taken now covers the log up to this position; on recovery it is
    /// the bound back to which the engine replays compensators.
    /// </summary>
    public long LastEventSequence
    {
        get { lock (_seqLock) return _lastEventSequence; }
    }

    /// <summary>
    /// Record the sequence number of an appended event, keeping the running maximum.
    /// Safe to call concurrently from parallel firing tasks within a step.
    /// </summary>
    internal void RecordEventSequence(long sequenceNumber)
    {
        lock (_seqLock)
            if (sequenceNumber > _lastEventSequence) _lastEventSequence = sequenceNumber;
    }

    // ─── Message-wait state (engine-side; never snapshotted) ─────────────────
    // When Resume delivers a message, the payload is stored here keyed by transition id.
    // StepInstance merges it into the reserved input data when that MessageTransition fires,
    // making the transition eligible for one step without exposing this as a net-level concept.

    private readonly Dictionary<string, TokenData> _pendingMessages = new();

    internal void SetPendingMessage(string transitionId, TokenData payload)
    {
        lock (_pendingMessages) _pendingMessages[transitionId] = payload;
    }

    internal TokenData? GetPendingMessage(string transitionId)
    {
        lock (_pendingMessages)
            return _pendingMessages.TryGetValue(transitionId, out var p) ? p : null;
    }

    internal bool HasPendingMessage(string transitionId)
    {
        lock (_pendingMessages) return _pendingMessages.ContainsKey(transitionId);
    }

    // ─── Control-plane signal (engine-side; never snapshotted) ───────────────
    // An operator/host (or an activity) raises Suspend or Cancel; ExecuteToCompletion honours it at
    // the next step boundary (drain). The field is volatile so a request raised on another task is
    // observed by the stepping loop; RequestCancel writes its parameters before the volatile signal,
    // so a reader that sees Cancel also sees the reason/compensate flag (release semantics).

    private volatile ControlSignal _controlSignal = ControlSignal.None;
    private string _cancelReason = string.Empty;
    private bool _cancelCompensate = true;

    internal ControlSignal ControlSignal => _controlSignal;
    internal string CancelReason => _cancelReason;
    internal bool CancelCompensate => _cancelCompensate;

    internal void RequestSuspend() => _controlSignal = ControlSignal.Suspend;

    internal void RequestCancel(string reason, bool compensate)
    {
        _cancelReason = reason ?? string.Empty;
        _cancelCompensate = compensate;
        _controlSignal = ControlSignal.Cancel;   // publish last
    }

    internal void ClearControlSignal() => _controlSignal = ControlSignal.None;

    // ─── Recovery state (engine-side; never snapshotted) ─────────────────────
    // A recovery point pushes a frame on entry and pops it on clean exit, so the stack
    // brackets the active scopes. The innermost frame is the rollback anchor. This state
    // is deliberately outside WorkflowSnapshot: retry budgets must survive a rollback.

    private readonly object _recoveryLock = new();
    private readonly Stack<RecoveryFrame> _recoveryStack = new();

    /// <summary>Sequence numbers of completed transitions already compensated, so a staged
    /// rollback that escalates across scopes never undoes the same effect twice.</summary>
    private readonly HashSet<long> _compensatedSequences = new();

    internal void PushRecoveryFrame(RecoveryFrame frame)
    {
        lock (_recoveryLock) _recoveryStack.Push(frame);
    }

    /// <summary>The innermost active recovery frame (the rollback anchor), or null if none.</summary>
    internal RecoveryFrame? PeekRecoveryFrame()
    {
        lock (_recoveryLock) return _recoveryStack.Count > 0 ? _recoveryStack.Peek() : null;
    }

    internal RecoveryFrame? PopRecoveryFrame()
    {
        lock (_recoveryLock) return _recoveryStack.Count > 0 ? _recoveryStack.Pop() : null;
    }

    /// <summary>True if this completed transition has not yet been compensated; records it as compensated.</summary>
    internal bool TryMarkCompensated(long sequenceNumber)
    {
        lock (_recoveryLock) return _compensatedSequences.Add(sequenceNumber);
    }

    public WorkflowInstance(string id, WorkflowNet workflow, Marking marking)
    {
        Id = id;
        Workflow = workflow ?? throw new ArgumentNullException(nameof(workflow));
        Marking = marking ?? throw new ArgumentNullException(nameof(marking));
        Variables = new ConcurrentDictionary<string, object>();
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
            return sinkPlace != null && Marking.CountAt(sinkPlace) > 0;
        }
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
    Cancelled,

    /// <summary>
    /// Instance is parked on one or more message-wait transitions and has no
    /// auto-fire-eligible transitions. The instance has been snapshotted and its
    /// correlation(s) registered; it will be reconstituted by engine.Resume() when
    /// a matching message arrives.
    /// </summary>
    Waiting,

    /// <summary>
    /// Instance failed and was cleanly rolled back: every completed activity's
    /// Compensate() ran successfully (total abort — "no harm, no foul").
    /// </summary>
    Compensated,

    /// <summary>
    /// Instance failed and a compensator itself threw during rollback. The instance
    /// is left partially compensated and needs manual intervention.
    /// </summary>
    CompensationFailed,

    /// <summary>
    /// Instance was suspended by the control plane (operator/host pause). It quiesced to a step
    /// boundary and was snapshotted; this is a consistent, resumable checkpoint — not a failure.
    /// Resume with RestartFromSnapshot + ExecuteToCompletion.
    /// </summary>
    Suspended,

    /// <summary>
    /// Transient: a cancellation was honoured and the engine is running compensation. The instance
    /// settles to <see cref="Cancelled"/> (or <see cref="CompensationFailed"/> if a compensator threw).
    /// </summary>
    Cancelling
}

/// <summary>A control-plane request raised against a running instance, honoured at the next step boundary.</summary>
internal enum ControlSignal
{
    None,
    Suspend,
    Cancel
}
