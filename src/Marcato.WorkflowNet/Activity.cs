using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Marcato.PetriNet;

namespace Marcato.WorkflowNet;

/// <summary>
/// Context provided to activities during execution
/// </summary>
public interface IActivityContext
{
    string WorkflowInstanceId { get; }
    string? WorkflowName { get; }

    /// <summary>
    /// The instance's variables — its initialization parameters, fixed for the run. Read-only: an
    /// activity reads them but cannot mutate them. The token (<see cref="IToken.Data"/>) is the
    /// sanctioned dataflow between steps; variables are not a side channel, which also avoids races
    /// when parallel fork branches run concurrently.
    /// </summary>
    IReadOnlyDictionary<string, object> WorkflowVariables { get; }
    IServiceProvider ServiceProvider { get; }
    ILogger Logger { get; }

    /// <summary>
    /// Cancellation for this activity execution. Fires on a per-step timeout, on instance/host
    /// cancellation passed to the engine, or on shutdown. Activities that do I/O should forward this
    /// token to their async calls so the work can actually be stopped; cancellation is cooperative,
    /// so uncooperative work (blocking calls, tight loops) is stopped only best-effort.
    /// </summary>
    CancellationToken CancellationToken { get; }

    /// <summary>
    /// Static per-step configuration declared in the workflow definition (the <c>with:</c> block
    /// of a serialized step). Distinct from token <see cref="IToken.Data"/>: config is fixed at
    /// authoring time and identical for every instance, whereas token data flows and mutates at
    /// runtime. Empty for steps with no declared config.
    /// </summary>
    IReadOnlyDictionary<string, object> Config { get; }
}

/// <summary>
/// Token data passed through workflow
/// </summary>
public interface IToken
{
    IDictionary<string, object> Data { get; }
}

/// <summary>
/// Base class for workflow activities.
///
/// Activities are stateless — all per-execution data arrives via parameters.
/// This means the same Activity instance can be safely shared across concurrent
/// workflow instances; no cloning is required.
///
/// Implement Execute(context, incomingToken) and return a TokenData containing
/// the output data for downstream activities. Use CopyData(incomingToken) as a
/// starting point to carry existing keys forward, then set only the keys you own.
/// </summary>
public abstract class Activity
{
    private string? _id;

    /// <summary>
    /// Unique identifier for this activity instance (defaults to class name).
    /// The workflow engine appends a GUID suffix to transition IDs to prevent
    /// collisions when the same activity type appears multiple times in a workflow.
    /// </summary>
    public string Id
    {
        get => _id ?? GetType().Name;
        set => _id = value;
    }

    public string ActivityType => GetType().Name;

    public virtual string? DisplayName => null;

    /// <summary>
    /// Execute this activity and return updated token data.
    /// Both parameters are always non-null when called by the engine.
    /// </summary>
    public abstract Task<TokenData> Execute(IActivityContext context, IToken incomingToken);

    /// <summary>
    /// Undo this activity's external side effects during recovery.
    ///
    /// The engine invokes Compensate on every completed activity, newest-completion-first,
    /// when the workflow aborts. <paramref name="ownOutput"/> carries the exact token data this
    /// activity produced (its recorded OutputData); <paramref name="cause"/> describes the failure
    /// that triggered the rollback.
    ///
    /// The default is a no-op: pure, read-only, and routing activities have nothing to undo.
    /// Override it on activities with external effects (charges, emails, provisioning).
    /// A compensator must be idempotent and safe to run against partially-applied state;
    /// if it throws, the engine stops and marks the instance CompensationFailed.
    /// </summary>
    public virtual Task Compensate(IActivityContext context, IToken ownOutput, WorkflowError cause)
        => Task.CompletedTask;

    /// <summary>
    /// Return a copy of the incoming token's data as a starting point for the result.
    /// Set only the keys this activity owns on top of the returned copy.
    /// </summary>
    protected static TokenData CopyData(IToken incomingToken)
    {
        var result = new TokenData();
        foreach (var kvp in incomingToken.Data)
            result.SetValue(kvp.Key, kvp.Value);
        return result;
    }

    /// <summary>
    /// Log an informational message scoped to this activity.
    /// </summary>
    protected void Log(IActivityContext context, string message)
        => context.Logger.LogInformation("[{ActivityId}] {Message}", Id, message);
}
