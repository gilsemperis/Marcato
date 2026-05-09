using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using VibeWorkflow.PetriNet;

namespace VibeWorkflow.WorkflowNet;

/// <summary>
/// Context provided to activities during execution
/// </summary>
public interface IActivityContext
{
    string WorkflowInstanceId { get; }
    string? WorkflowName { get; }
    IDictionary<string, object> WorkflowVariables { get; }
    IServiceProvider ServiceProvider { get; }
    IList<string> ExecutionLog { get; }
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
    /// Append a timestamped message to the workflow execution log.
    /// </summary>
    protected void Log(IActivityContext context, string message)
    {
        var timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff");
        context.ExecutionLog.Add($"[{timestamp}] {Id}: {message}");
    }
}
