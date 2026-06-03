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
/// Data contract:
///   • The incoming token's data is injected as <c>$data</c> (a hashtable): read inputs via
///     <c>$data['key']</c>.
///   • Emit a hashtable to merge its entries onto the outgoing token. Across parallel branches use
///     disjoint keys (the engine joins branches last-write-wins).
///   • Warning / Verbose / Information streams are forwarded to the activity logger; anything on the
///     error stream (or a thrown terminating error) fails the step, so the engine's retry /
///     compensation can take over.
/// </summary>
public sealed class ScriptBlockActivity : Activity
{
    private readonly string _script;
    private readonly ScriptRunspacePool _pool;

    public ScriptBlockActivity(string id, string script, ScriptRunspacePool pool)
    {
        Id = id;
        _script = script ?? throw new ArgumentNullException(nameof(script));
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
    }

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var result = CopyData(incomingToken);

        using var ps = AutomationPowerShell.Create();
        ps.RunspacePool = _pool.Pool;
        // Bind the token data to a $data parameter so the script reads inputs explicitly — captured
        // closures don't transfer across runspaces, so inputs must arrive this way, not by ambient state.
        ps.AddScript("param($data)\n" + _script).AddParameter("data", ToHashtable(incomingToken.Data));

        PSDataCollection<PSObject> output;
        try
        {
            output = await Task.Factory.FromAsync(ps.BeginInvoke(), ps.EndInvoke);
        }
        catch (Exception ex)
        {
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
                    if (Unwrap(entry.Value) is { } value)
                        result.SetValue(entry.Key?.ToString() ?? string.Empty, value);

        return result;
    }

    private static Hashtable ToHashtable(IDictionary<string, object> data)
    {
        var ht = new Hashtable();
        foreach (var kvp in data) ht[kvp.Key] = kvp.Value;
        return ht;
    }

    // PowerShell wraps values in PSObject; store the underlying CLR value on the token.
    private static object? Unwrap(object? value) => value is PSObject pso ? pso.BaseObject : value;
}
