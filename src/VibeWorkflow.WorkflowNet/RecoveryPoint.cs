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
/// Entry marker for a recovery scope. Carries the scope id and the resume policy so the
/// engine can build the recovery frame when this transition fires. Pass-through on data.
/// </summary>
internal sealed class RecoveryPointEnterActivity : Activity
{
    public string ScopeId { get; }

    /// <summary>How a failure inside this scope is resumed or escalated.</summary>
    public RecoveryPolicy Policy { get; }

    public RecoveryPointEnterActivity(string scopeId, string activityId, RecoveryPolicy policy)
    {
        ScopeId = scopeId;
        Id = activityId;
        Policy = policy;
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

    /// <summary>How a failure inside this scope is resumed or escalated.</summary>
    public RecoveryPolicy Policy { get; }

    /// <summary>Rollback-and-resume attempts already made for this scope.</summary>
    public int AttemptsMade { get; set; }

    /// <summary>
    /// Compensate only events with a sequence number strictly greater than this when
    /// rolling back to this scope. Starts at the entry sequence; after a resume it is bumped
    /// past the events of the failed attempt so a later rollback does not re-undo them.
    /// </summary>
    public long CompensationFloor { get; set; }

    public RecoveryFrame(string scopeId, WorkflowSnapshot snapshot, RecoveryPolicy policy)
    {
        ScopeId = scopeId;
        Snapshot = snapshot;
        Policy = policy;
        CompensationFloor = snapshot.EventSequenceNumber;
    }
}
