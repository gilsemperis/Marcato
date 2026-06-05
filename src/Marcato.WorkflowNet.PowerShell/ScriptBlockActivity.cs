using System;
using System.Collections;
using System.Collections.Generic;
using System.Management.Automation;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Marcato.PetriNet;
using Marcato.WorkflowNet;
using AutomationPowerShell = System.Management.Automation.PowerShell;

namespace Marcato.WorkflowNet.PowerShell;

/// <summary>
/// A workflow activity whose body is a PowerShell script, run in a runspace borrowed from a shared
/// <see cref="ScriptRunspacePool"/>. Because each execution takes its own runspace, fork branches
/// run as genuinely concurrent PowerShell — the dependency-graph-with-joins that the language has
/// no native way to express.
///
/// Data contract — the script receives these variables:
///   • <c>$data</c> — the incoming token's data (read inputs via <c>$data['key']</c>). Emit a
///     hashtable to merge its entries onto the outgoing token; across parallel branches use disjoint
///     keys (the engine joins branches last-write-wins).
///   • <c>$config</c> — the step's static configuration (the DSL <c>-With</c> block / a definition's
///     <c>with:</c>), read-only.
///   • <c>$workflowVariables</c> — the instance's variables (its initialization parameters),
///     read-only.
///   • <c>$instanceId</c>, <c>$workflowName</c> — for correlation / logging.
///
/// <c>$config</c> and <c>$workflowVariables</c> are read-only snapshots: a script may edit its local
/// copy, but the change does not flow back — they are inputs, not a side channel.
///
/// Warning / Verbose / Information streams are forwarded to the activity logger; anything on the
/// error stream (or a thrown terminating error) fails the step, so the engine's retry / compensation
/// can take over.
/// </summary>
public sealed class ScriptBlockActivity : Activity
{
    private readonly string _script;
    private readonly ScriptRunspacePool _pool;
    private readonly IReadOnlyDictionary<string, object> _config;

    public ScriptBlockActivity(string id, string script, ScriptRunspacePool pool,
        IReadOnlyDictionary<string, object>? config = null)
    {
        Id = id;
        _script = script ?? throw new ArgumentNullException(nameof(script));
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _config = config ?? new Dictionary<string, object>();
    }

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var result = CopyData(incomingToken);

        using var ps = AutomationPowerShell.Create();
        ps.RunspacePool = _pool.Pool;
        // Bind inputs as explicit parameters — captured closures don't transfer across runspaces, so
        // everything the script sees must arrive this way, not by ambient state. $config and
        // $workflowVariables are fresh hashtables (read-only snapshots: edits don't flow back).
        ps.AddScript("param($data, $config, $workflowVariables, $instanceId, $workflowName)\n" + _script)
            .AddParameter("data", PsInterop.ToHashtable(incomingToken.Data))
            .AddParameter("config", PsInterop.ToHashtable(EffectiveConfig(context)))
            .AddParameter("workflowVariables", PsInterop.ToHashtable(context.WorkflowVariables))
            .AddParameter("instanceId", context.WorkflowInstanceId)
            .AddParameter("workflowName", context.WorkflowName);

        // Honor cancellation (per-step timeout or host cancellation): stop the running pipeline,
        // which interrupts the script at the next command boundary and returns the runspace to the
        // pool instead of leaving it busy until the script finishes on its own.
        using var cancelReg = context.CancellationToken.Register(() =>
        {
            try { ps.Stop(); } catch { /* already stopping/disposed */ }
        });

        PSDataCollection<PSObject> output;
        try
        {
            output = await Task.Factory.FromAsync(ps.BeginInvoke(), ps.EndInvoke);
        }
        catch (Exception ex)
        {
            // If we were cancelled, surface that as cancellation (ps.Stop threw PipelineStopped).
            context.CancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException($"Script step '{Id}' threw: {ex.Message}", ex);
        }

        foreach (var w in ps.Streams.Warning) context.Logger.LogWarning("[{Id}] {Message}", Id, w.Message);
        foreach (var v in ps.Streams.Verbose) context.Logger.LogInformation("[{Id}] {Message}", Id, v.Message);
        foreach (var i in ps.Streams.Information) context.Logger.LogInformation("[{Id}] {Message}", Id, i.MessageData);

        if (ps.Streams.Error.Count > 0)
            throw new InvalidOperationException($"Script step '{Id}' wrote to the error stream: {ps.Streams.Error[0]}");

        // Merge every emitted hashtable/dictionary onto the token (null values are dropped).
        foreach (var obj in output)
            if (obj?.BaseObject is IDictionary dict)
                foreach (DictionaryEntry entry in dict)
                    if (PsInterop.Unwrap(entry.Value) is { } value)
                        result.SetValue(entry.Key?.ToString() ?? string.Empty, value);

        return result;
    }

    // The step's static config: a definition's with: block (context.Config) overlaid by the
    // activity's own constructor config (the DSL -With), the latter winning on key collisions.
    private Dictionary<string, object> EffectiveConfig(IActivityContext context)
    {
        var merged = new Dictionary<string, object>();
        foreach (var kv in context.Config) merged[kv.Key] = kv.Value;
        foreach (var kv in _config) merged[kv.Key] = kv.Value;
        return merged;
    }
}
