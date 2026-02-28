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
    /// <summary>
    /// Unique identifier for the workflow instance
    /// </summary>
    string WorkflowInstanceId { get; }

    /// <summary>
    /// Name of the workflow
    /// </summary>
    string? WorkflowName { get; }

    /// <summary>
    /// Shared workflow variables accessible to all activities
    /// </summary>
    IDictionary<string, object> WorkflowVariables { get; }

    /// <summary>
    /// Service provider for dependency injection
    /// </summary>
    IServiceProvider ServiceProvider { get; }

    /// <summary>
    /// Log entries created during workflow execution
    /// </summary>
    IList<string> ExecutionLog { get; }
}

/// <summary>
/// Token data passed through workflow
/// </summary>
public interface IToken
{
    /// <summary>
    /// Data payload of the token
    /// </summary>
    IDictionary<string, object> Data { get; }
}

/// <summary>
/// Base class for workflow activities
/// Each activity represents a unit of work in a workflow
/// </summary>
public abstract class Activity
{
    private string? _id;

    /// <summary>
    /// Unique identifier for this activity instance (defaults to class name)
    /// </summary>
    public string Id
    {
        get => _id ?? GetType().Name;
        set => _id = value;
    }

    /// <summary>
    /// Activity type (class name)
    /// </summary>
    public string ActivityType => GetType().Name;

    /// <summary>
    /// Display name for this activity
    /// </summary>
    public virtual string? DisplayName => null;

    /// <summary>
    /// Activity execution context (injected by workflow engine)
    /// </summary>
    internal IActivityContext? Context { get; set; }

    /// <summary>
    /// Incoming token with data from previous activity (injected by workflow engine)
    /// </summary>
    internal IToken? IncomingToken { get; set; }

    /// <summary>
    /// Execute this activity and return updated token data
    /// </summary>
    public abstract Task<TokenData> Execute();

    /// <summary>
    /// Get the current activity context
    /// </summary>
    protected IActivityContext GetContext()
    {
        if (Context == null)
            throw new InvalidOperationException(
                "Activity context not available. Activity must be executed by WorkflowEngine.");
        return Context;
    }

    /// <summary>
    /// Get the incoming token
    /// </summary>
    protected IToken GetIncomingToken()
    {
        if (IncomingToken == null)
            throw new InvalidOperationException(
                "Incoming token not available. Activity must be executed by WorkflowEngine.");
        return IncomingToken;
    }

    /// <summary>
    /// Log a message during activity execution
    /// </summary>
    protected void Log(string message)
    {
        var context = GetContext();
        var timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff");
        context.ExecutionLog.Add($"[{timestamp}] {Id}: {message}");
    }
}
