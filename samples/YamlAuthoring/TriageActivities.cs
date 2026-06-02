using System.Threading.Tasks;
using Marcato.PetriNet;
using Marcato.WorkflowNet;

namespace YamlAuthoring;

// Three small, *generic* activities. None of them hard-codes a message, a queue, or a channel —
// each reads its behavior from the step's `with:` block, surfaced by the engine as
// IActivityContext.Config. That is the whole point: the YAML drives behavior, so the same
// activity type is reused at several steps with different config, and the workflow can be
// re-shaped by editing the file with no code change.
//
// These are the types the host puts on the ActivityRegistry allow-list. The loader will only ever
// instantiate a name that maps to one of them.

/// <summary>Logs the message from <c>with: { message: ... }</c>.</summary>
public sealed class LogActivity : Activity
{
    public override Task<TokenData> Execute(IActivityContext ctx, IToken token)
    {
        var message = ctx.Config.TryGetValue("message", out var m) ? m?.ToString() : "(no 'message' in with:)";
        Log(ctx, message!);
        return Task.FromResult(CopyData(token));
    }
}

/// <summary>Assigns the ticket to the queue named in <c>with: { queue: ... }</c>, recording it on the token.</summary>
public sealed class AssignActivity : Activity
{
    public override Task<TokenData> Execute(IActivityContext ctx, IToken token)
    {
        var queue = (ctx.Config.TryGetValue("queue", out var q) ? q?.ToString() : null) ?? "default";

        var result = CopyData(token);
        result.SetValue("assignedQueue", queue);
        Log(ctx, $"assigned to the '{queue}' queue");
        return Task.FromResult(result);
    }
}

/// <summary>Notifies the owner over <c>with: { channel: ... }</c>, reading the queue chosen upstream off the token.</summary>
public sealed class NotifyActivity : Activity
{
    public override Task<TokenData> Execute(IActivityContext ctx, IToken token)
    {
        var channel = (ctx.Config.TryGetValue("channel", out var c) ? c?.ToString() : null) ?? "log";
        var queue = token.Data.TryGetValue("assignedQueue", out var q) ? q?.ToString() : "?";

        Log(ctx, $"notifying the '{queue}' queue owner via {channel}");
        return Task.FromResult(CopyData(token));
    }
}
