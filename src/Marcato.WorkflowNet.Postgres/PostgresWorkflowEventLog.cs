using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace Marcato.WorkflowNet.Postgres;

/// <summary>
/// Postgres-backed implementation of <see cref="IWorkflowEventLog"/>. One row per event in the
/// events table; per-instance monotonic <c>sequence_number</c> assigned under an advisory lock so
/// concurrent appends to the same instance can't collide. The lock is keyed on
/// <c>hashtext(instance_id)</c>, so appends to different instances proceed in parallel without
/// contention.
///
/// Subscriptions for the audit feed live on the sibling
/// <see cref="PostgresWorkflowEventStream"/> backed by LISTEN/NOTIFY against the same table.
/// </summary>
public sealed class PostgresWorkflowEventLog : IWorkflowEventLog
{
    private readonly PostgresStoreOptions _options;

    public PostgresWorkflowEventLog(PostgresStoreOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public async Task<long> AppendAsync(WorkflowEvent evt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evt);

        await using var conn = new NpgsqlConnection(_options.ConnectionString);
        await conn.OpenAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        // Per-instance lock so MAX(seq)+1 is race-free; released at transaction end.
        await using (var lockCmd = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtext(@id))", conn, tx))
        {
            lockCmd.Parameters.AddWithValue("id", evt.WorkflowInstanceId);
            await lockCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        long nextSeq;
        await using (var seqCmd = new NpgsqlCommand(
            $"SELECT COALESCE(MAX(sequence_number), 0) + 1 FROM {_options.EventsTable} WHERE instance_id = @id",
            conn, tx))
        {
            seqCmd.Parameters.AddWithValue("id", evt.WorkflowInstanceId);
            nextSeq = (long)(await seqCmd.ExecuteScalarAsync(cancellationToken))!;
        }

        // Serialize the concrete event through the base type so the [JsonPolymorphic] discriminator
        // is emitted. Stamp the assigned sequence onto the persisted record so loaders see the same
        // value the engine sees from the return of AppendAsync.
        var stamped = evt with { SequenceNumber = nextSeq };
        var kind = ResolveKind(stamped);
        var json = JsonSerializer.Serialize<WorkflowEvent>(stamped, WorkflowJson.Options);

        await using (var insert = new NpgsqlCommand(
            $@"INSERT INTO {_options.EventsTable}
                 (instance_id, sequence_number, event_kind, event_json)
               VALUES (@id, @seq, @kind, @json::jsonb)",
            conn, tx))
        {
            insert.Parameters.AddWithValue("id",   evt.WorkflowInstanceId);
            insert.Parameters.AddWithValue("seq",  nextSeq);
            insert.Parameters.AddWithValue("kind", kind);
            insert.Parameters.AddWithValue("json", json);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return nextSeq;
    }

    public async Task<IReadOnlyList<WorkflowEvent>> ReadInstanceAsync(
        string instanceId,
        long afterSequenceNumber = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

        await using var conn = new NpgsqlConnection(_options.ConnectionString);
        await conn.OpenAsync(cancellationToken);

        await using var cmd = new NpgsqlCommand(
            $@"SELECT event_json
                 FROM {_options.EventsTable}
                WHERE instance_id = @id
                  AND sequence_number > @after
             ORDER BY sequence_number ASC",
            conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        cmd.Parameters.AddWithValue("after", afterSequenceNumber);

        var results = new List<WorkflowEvent>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var json = reader.GetString(0);
            var evt = JsonSerializer.Deserialize<WorkflowEvent>(json, WorkflowJson.Options)
                ?? throw new InvalidOperationException(
                    $"Event row for instance '{instanceId}' deserialized to null.");
            results.Add(evt);
        }
        return results;
    }

    // The polymorphism attribute owns the canonical discriminator; this is a parallel column
    // for indexability and ops-side filtering ("show me all WorkflowFailedEvents this week").
    // Kept in sync by mapping each runtime type to the same string the attribute declares.
    private static string ResolveKind(WorkflowEvent evt) => evt switch
    {
        WorkflowStartedEvent         => "workflow-started",
        WorkflowCompletedEvent       => "workflow-completed",
        WorkflowFailedEvent          => "workflow-failed",
        TransitionStartedEvent       => "transition-started",
        TransitionCompletedEvent     => "transition-completed",
        TransitionFailedEvent        => "transition-failed",
        CompensationStartedEvent     => "compensation-started",
        CompensatedEvent             => "compensated",
        CompensationFailedEvent      => "compensation-failed",
        RecoveryPointEnteredEvent    => "recovery-point-entered",
        RecoveryPointExitedEvent     => "recovery-point-exited",
        RecoveryPointRolledBackEvent => "recovery-point-rolled-back",
        RecoveryPointEscalatedEvent  => "recovery-point-escalated",
        WorkflowSuspendedEvent       => "workflow-suspended",
        WorkflowResumedEvent         => "workflow-resumed",
        WaitTimedOutEvent            => "wait-timed-out",
        _ => throw new InvalidOperationException(
            $"Unrecognized event type {evt.GetType().Name}. Register it on WorkflowEvent's [JsonDerivedType] list AND in PostgresWorkflowEventLog.ResolveKind.")
    };
}
