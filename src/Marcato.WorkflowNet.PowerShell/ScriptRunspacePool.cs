using System;
using System.Management.Automation.Runspaces;

namespace Marcato.WorkflowNet.PowerShell;

/// <summary>
/// Owns a pool of PowerShell runspaces shared by <see cref="ScriptBlockActivity"/> instances.
///
/// Runspaces are not thread-safe and a single runspace runs one script at a time, but the workflow
/// engine fires fork branches concurrently (one step, <c>Task.WhenAll</c>). So concurrent script
/// steps each borrow their own runspace from this pool — that is what turns a parallel fork into
/// genuinely parallel PowerShell.
///
/// Uses the full default session state (all built-in modules) — this is an orchestration tool for
/// trusted, admin-authored scripts, not a sandbox; restricting the language would defeat the point.
/// </summary>
public sealed class ScriptRunspacePool : IDisposable
{
    /// <summary>The underlying pool, assigned to each <c>PowerShell</c> instance's RunspacePool.</summary>
    public RunspacePool Pool { get; }

    /// <param name="maxConcurrency">Max runspaces (parallelism). Defaults to the processor count.</param>
    public ScriptRunspacePool(int maxConcurrency = 0)
    {
        var iss = InitialSessionState.CreateDefault();
        Pool = RunspaceFactory.CreateRunspacePool(iss);
        Pool.SetMinRunspaces(1);
        Pool.SetMaxRunspaces(maxConcurrency > 0 ? maxConcurrency : Environment.ProcessorCount);
        Pool.Open();
    }

    public void Dispose() => Pool.Dispose();
}
