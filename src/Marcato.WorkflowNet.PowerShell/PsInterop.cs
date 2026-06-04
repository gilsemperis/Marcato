using System.Collections;
using System.Collections.Generic;
using System.Management.Automation;

namespace Marcato.WorkflowNet.PowerShell;

/// <summary>Shared marshaling between token data and PowerShell.</summary>
internal static class PsInterop
{
    /// <summary>Key/value pairs → a hashtable for injection as a PowerShell variable. Accepts any
    /// dictionary shape (token data, read-only Config, instance Variables).</summary>
    public static Hashtable ToHashtable(IEnumerable<KeyValuePair<string, object>> data)
    {
        var ht = new Hashtable();
        foreach (var kvp in data) ht[kvp.Key] = kvp.Value;
        return ht;
    }

    /// <summary>PowerShell wraps values in PSObject; return the underlying CLR value.</summary>
    public static object? Unwrap(object? value) => value is PSObject pso ? pso.BaseObject : value;
}
