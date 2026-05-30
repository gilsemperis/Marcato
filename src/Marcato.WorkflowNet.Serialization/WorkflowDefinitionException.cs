using System;

namespace Marcato.WorkflowNet.Serialization;

/// <summary>
/// Raised when a workflow definition cannot be parsed, validated, or loaded: a malformed document,
/// a duplicate or missing step name, an unregistered activity, or an unparseable guard. Because
/// definitions are hand-edited, messages aim to point at the specific offending node.
/// </summary>
public sealed class WorkflowDefinitionException : Exception
{
    public WorkflowDefinitionException(string message) : base(message) { }
    public WorkflowDefinitionException(string message, Exception inner) : base(message, inner) { }
}
