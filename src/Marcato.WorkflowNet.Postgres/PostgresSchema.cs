using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace Marcato.WorkflowNet.Postgres;

/// <summary>
/// DDL bootstrap for the event and snapshot tables. Idempotent — safe to call on every host
/// startup. Production deployments may prefer running a versioned migration tool instead;
/// this method is here for sample and test convenience.
/// </summary>
public static class PostgresSchema
{
    /// <summary>
    /// Create the events and snapshots tables (and supporting index) under the configured schema
    /// and table prefix, if they don't already exist.
    /// </summary>
    public static async Task EnsureCreatedAsync(PostgresStoreOptions options, CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(options.ConnectionString);
        await conn.OpenAsync(ct);

        // The `id` column is the *stream-global* position used by IWorkflowEventStream subscribers
        // (distinct from sequence_number, which is per-instance). The AFTER-INSERT trigger fires
        // pg_notify so the stream impl can tail-follow without polling.
        var ddl = $@"
CREATE TABLE IF NOT EXISTS {options.EventsTable} (
    id              bigserial   PRIMARY KEY,
    instance_id     text        NOT NULL,
    sequence_number bigint      NOT NULL,
    event_kind      text        NOT NULL,
    event_json      jsonb       NOT NULL,
    created_at      timestamptz NOT NULL DEFAULT now(),
    UNIQUE (instance_id, sequence_number)
);

CREATE INDEX IF NOT EXISTS ix_{options.TablePrefix}workflow_events_instance
    ON {options.EventsTable} (instance_id, sequence_number);

CREATE INDEX IF NOT EXISTS ix_{options.TablePrefix}workflow_events_kind
    ON {options.EventsTable} (event_kind);

CREATE OR REPLACE FUNCTION {options.Schema}.{options.TablePrefix}notify_workflow_event()
    RETURNS trigger AS $$
BEGIN
    -- NOTIFY is transactional in Postgres — delivered to listeners on commit, not on insert,
    -- so subscribers only see fully-committed rows. Payload is the row's stream id; subscriber
    -- fetches the JSON to keep notifications cheap (8KB limit per NOTIFY payload).
    PERFORM pg_notify('{options.TablePrefix}workflow_events', NEW.id::text);
    RETURN NEW;
END;
$$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS trg_{options.TablePrefix}workflow_events_notify ON {options.EventsTable};
CREATE TRIGGER trg_{options.TablePrefix}workflow_events_notify
    AFTER INSERT ON {options.EventsTable}
    FOR EACH ROW EXECUTE FUNCTION {options.Schema}.{options.TablePrefix}notify_workflow_event();

CREATE TABLE IF NOT EXISTS {options.SnapshotsTable} (
    instance_id           text        PRIMARY KEY,
    event_sequence_number bigint      NOT NULL,
    status                text        NOT NULL DEFAULT '',
    snapshot_json         jsonb       NOT NULL,
    created_at            timestamptz NOT NULL DEFAULT now()
);

-- status mirrors WorkflowSnapshot.Status; promoted to a column so ListWaitingAsync can index the
-- 'Waiting' rows for startup rehydration without parsing snapshot_json. ADD COLUMN covers tables
-- created before this column existed.
ALTER TABLE {options.SnapshotsTable} ADD COLUMN IF NOT EXISTS status text NOT NULL DEFAULT '';

CREATE INDEX IF NOT EXISTS ix_{options.TablePrefix}workflow_snapshots_status
    ON {options.SnapshotsTable} (status);
";

        await using var cmd = new NpgsqlCommand(ddl, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
