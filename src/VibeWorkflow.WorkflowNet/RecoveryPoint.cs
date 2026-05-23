using System.Threading.Tasks;
using VibeWorkflow.PetriNet;

namespace VibeWorkflow.WorkflowNet;

// ─── RecoveryPoint marker activities ─────────────────────────────────────────
//
// A RecoveryPoint wraps a single-entry/single-exit (SESE) fragment of the net. The
// builder brackets the scope body between two marker transitions whose activities are
// pure pass-throughs for token data (like the AND/XOR routing activities), but which the
// engine recognises by type to drive the recovery-point stack:
//
//   ... → (enter: RecoveryPointEnterActivity) → [scope body] → (exit: RecoveryPointExitActivity) → ...
//
// On enter completing, the engine snapshots the marking and pushes a recovery frame.
// On exit completing, it pops the matching frame. On an unhandled failure inside the
// scope, the innermost frame is the rollback anchor.

/// <summary>
/// Entry marker for a recovery scope. Carries the scope id and the retry budget so the
/// engine can build the recovery frame when this transition fires. Pass-through on data.
/// </summary>
internal sealed class RecoveryPointEnterActivity : Activity
{
    public string ScopeId { get; }

    /// <summary>How many times the scope may be rolled back and resumed before escalating.</summary>
    public int MaxRetries { get; }

    public RecoveryPointEnterActivity(string scopeId, string activityId, int maxRetries)
    {
        ScopeId = scopeId;
        Id = activityId;
        MaxRetries = maxRetries;
    }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, $"RecoveryPoint '{ScopeId}': entering scope (snapshot anchor)");
        return Task.FromResult(CopyData(incomingToken));
    }
}

/// <summary>
/// Exit marker for a recovery scope. Carries the scope id so the engine can pop the
/// matching recovery frame when this transition fires. Pass-through on data.
/// </summary>
internal sealed class RecoveryPointExitActivity : Activity
{
    public string ScopeId { get; }

    public RecoveryPointExitActivity(string scopeId, string activityId)
    {
        ScopeId = scopeId;
        Id = activityId;
    }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, $"RecoveryPoint '{ScopeId}': exiting scope cleanly");
        return Task.FromResult(CopyData(incomingToken));
    }
}

// ─── Recovery frame (engine-side, per instance) ──────────────────────────────

/// <summary>
/// Runtime state for one active recovery scope, pushed on enter and popped on exit.
/// This is engine-side state and is deliberately NOT part of a <see cref="WorkflowSnapshot"/>:
/// the retry budget must survive a rollback (snapshotting it would reset it every rollback and
/// loop forever), and the compensation floor records how far this scope has already been undone.
/// </summary>
internal sealed class RecoveryFrame
{
    public string ScopeId { get; }

    /// <summary>The entry snapshot — the marking this scope rolls back to.</summary>
    public WorkflowSnapshot Snapshot { get; }

    /// <summary>Remaining rollback-and-resume attempts before this scope escalates.</summary>
    public int RemainingRetries { get; set; }

    /// <summary>
    /// Compensate only events with a sequence number strictly greater than this when
    /// rolling back to this scope. Starts at the entry sequence; after a resume it is bumped
    /// past the events of the failed attempt so a later rollback does not re-undo them.
    /// </summary>
    public long CompensationFloor { get; set; }

    public RecoveryFrame(string scopeId, WorkflowSnapshot snapshot, int maxRetries)
    {
        ScopeId = scopeId;
        Snapshot = snapshot;
        RemainingRetries = maxRetries;
        CompensationFloor = snapshot.EventSequenceNumber;
    }
}
