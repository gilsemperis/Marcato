using System;
using System.Threading;
using System.Threading.Tasks;
using Marcato.WorkflowNet;
using Marcato.WorkflowNet.Postgres;

namespace ExpenseFlow.Cli;

/// <summary>
/// Audit role: subscribes to the Postgres event stream via LISTEN/NOTIFY and prints every event
/// flowing through the workflow log, in real time, across all instances. No Kafka involved — the
/// audit feed is just Postgres + the IWorkflowEventStream interface.
/// </summary>
public static class AuditRole
{
    public static async Task<int> RunAsync(string postgresConnectionString, CancellationToken ct)
    {
        var opts = new PostgresStoreOptions { ConnectionString = postgresConnectionString };
        var stream = new PostgresWorkflowEventStream(opts);

        Console.WriteLine($"Audit role active — tailing workflow events from Postgres");
        Console.WriteLine("Press Ctrl-C to exit");
        Console.WriteLine();
        Console.WriteLine($"{"timestamp",-12} {"event",-32} {"seq",4} {"instance",-22} {"detail"}");
        Console.WriteLine(new string('-', 100));

        await foreach (var evt in stream.SubscribeAsync(cancellationToken: ct))
        {
            var detail = evt switch
            {
                TransitionStartedEvent s   => s.ActivityId,
                TransitionCompletedEvent s => $"{s.ActivityId}  ({s.Duration.TotalMilliseconds:F0}ms)",
                TransitionFailedEvent f    => $"{f.ActivityId}  FAILED: {f.ErrorMessage}",
                WorkflowStartedEvent      => $"initial data = {evt.WorkflowInstanceId}",
                WorkflowCompletedEvent c   => $"total {c.TotalDuration.TotalSeconds:F1}s",
                WorkflowFailedEvent f      => $"FAILED: {f.ErrorMessage}",
                WorkflowSuspendedEvent s   => $"waiting on {s.MessageType} / {s.CorrelationValue}",
                WorkflowResumedEvent r     => $"woke on {r.MessageType} / {r.CorrelationValue}",
                WaitTimedOutEvent t        => $"timeout fired ({t.TransitionId})",
                _ => ""
            };

            Console.WriteLine($"{evt.Timestamp:HH:mm:ss.fff} {Kind(evt),-32} {evt.SequenceNumber,4} {evt.WorkflowInstanceId,-22} {detail}");
        }
        return 0;
    }

    private static string Kind(WorkflowEvent evt) => evt switch
    {
        WorkflowStartedEvent         => "workflow-started",
        WorkflowCompletedEvent       => "workflow-completed",
        WorkflowFailedEvent          => "workflow-failed",
        TransitionStartedEvent       => "transition-started",
        TransitionCompletedEvent     => "transition-completed",
        TransitionFailedEvent        => "transition-failed",
        WorkflowSuspendedEvent       => "workflow-suspended",
        WorkflowResumedEvent         => "workflow-resumed",
        WaitTimedOutEvent            => "wait-timed-out",
        CompensationStartedEvent     => "compensation-started",
        CompensatedEvent             => "compensated",
        CompensationFailedEvent      => "compensation-failed",
        _ => evt.GetType().Name
    };
}
