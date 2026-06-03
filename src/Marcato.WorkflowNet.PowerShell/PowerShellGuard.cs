using System;
using System.Collections.Generic;
using System.Management.Automation;
using AutomationPowerShell = System.Management.Automation.PowerShell;

namespace Marcato.WorkflowNet.PowerShell;

/// <summary>
/// Compiles a PowerShell condition script into the <see cref="Func{T, TResult}"/> shape the engine
/// evaluates on a decision arc. The condition sees the token data as <c>$data</c> and its result is
/// coerced with PowerShell truthiness (so <c>$data['status'] -eq 'alert'</c> works as expected).
///
/// Evaluated on a runspace from the shared pool, so it is safe to call from the engine's threads.
/// Guards run during routing (not in a fork), so the per-evaluation pipeline cost is acceptable.
/// </summary>
public static class PowerShellGuard
{
    public static Func<IDictionary<string, object>, bool> Compile(string condition, ScriptRunspacePool pool)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(pool);

        return data =>
        {
            using var ps = AutomationPowerShell.Create();
            ps.RunspacePool = pool.Pool;
            ps.AddScript("param($data)\n" + condition).AddParameter("data", PsInterop.ToHashtable(data));

            var output = ps.Invoke();
            if (ps.Streams.Error.Count > 0)
                throw new InvalidOperationException($"Decision guard failed: {ps.Streams.Error[0]}");

            // PowerShell truthiness over the last emitted value (empty output is false).
            var last = output.Count > 0 ? output[output.Count - 1]?.BaseObject : null;
            return LanguagePrimitives.IsTrue(last);
        };
    }
}
