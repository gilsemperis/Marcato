using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace Marcato.WorkflowNet.Postgres;

/// <summary>
/// Postgres-backed implementation of <see cref="ISnapshotStore"/>. One row per instance — saves
/// upsert, replacing the previous snapshot, matching the in-memory store's "latest only" semantics.
/// </summary>
public sealed class PostgresSnapshotStore : ISnapshotStore
{
    private readonly PostgresStoreOptions _options;

    public PostgresSnapshotStore(PostgresStoreOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public async Task SaveAsync(WorkflowSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var json = JsonSerializer.Serialize(snapshot, WorkflowJson.Options);

        await using var conn = new NpgsqlConnection(_options.ConnectionString);
        await conn.OpenAsync(cancellationToken);

        await using var cmd = new NpgsqlCommand(
            $@"INSERT INTO {_options.SnapshotsTable}
                 (instance_id, event_sequence_number, snapshot_json, created_at)
               VALUES (@id, @seq, @json::jsonb, now())
               ON CONFLICT (instance_id) DO UPDATE
                   SET event_sequence_number = EXCLUDED.event_sequence_number,
                       snapshot_json         = EXCLUDED.snapshot_json,
                       created_at            = EXCLUDED.created_at",
            conn);
        cmd.Parameters.AddWithValue("id",   snapshot.WorkflowInstanceId);
        cmd.Parameters.AddWithValue("seq",  snapshot.EventSequenceNumber);
        cmd.Parameters.AddWithValue("json", json);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<WorkflowSnapshot?> LoadLatestAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

        await using var conn = new NpgsqlConnection(_options.ConnectionString);
        await conn.OpenAsync(cancellationToken);

        await using var cmd = new NpgsqlCommand(
            $"SELECT snapshot_json FROM {_options.SnapshotsTable} WHERE instance_id = @id",
            conn);
        cmd.Parameters.AddWithValue("id", instanceId);

        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        if (result is null or DBNull) return null;

        return JsonSerializer.Deserialize<WorkflowSnapshot>((string)result, WorkflowJson.Options)
            ?? throw new InvalidOperationException(
                $"Snapshot row for instance '{instanceId}' deserialized to null.");
    }
}
