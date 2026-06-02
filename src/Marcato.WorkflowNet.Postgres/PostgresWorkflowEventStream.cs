using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Npgsql;

namespace Marcato.WorkflowNet.Postgres;

/// <summary>
/// Postgres-backed <see cref="IWorkflowEventStream"/> using LISTEN/NOTIFY against the events
/// table. Each subscription owns a dedicated long-lived connection: LISTEN registers the channel,
/// notifications arrive asynchronously, the subscriber's <c>await foreach</c> drives consumption.
///
/// Catch-up + tail seam: on subscribe we open the LISTEN connection FIRST (so subsequent
/// notifications are queued), then snapshot the current max <c>id</c>, then SELECT catch-up rows
/// from the caller-supplied <c>from</c> up to that max. Notifications received while reading catch-up
/// are buffered; we dedupe by tracking the highest yielded stream id so a row covered by
/// catch-up isn't yielded again from a queued notification. Coalesced notifications
/// ("missed N, got latest") are handled by fetching everything up through the notified id.
///
/// Resource lifetime: the dedicated connection lives as long as the returned IAsyncEnumerable
/// is being iterated. Caller cancels via the token (or breaks out of the loop) → the iterator's
/// finally block closes the connection and ends LISTEN.
/// </summary>
public sealed class PostgresWorkflowEventStream : IWorkflowEventStream
{
    private readonly PostgresStoreOptions _options;

    public PostgresWorkflowEventStream(PostgresStoreOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public async IAsyncEnumerable<WorkflowEvent> SubscribeAsync(
        long? from = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Bounded so a slow consumer can't grow memory unbounded. 1024 is generous for demo /
        // interactive use; production users would size this.
        var pending = Channel.CreateBounded<long>(new BoundedChannelOptions(1024)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true
        });

        await using var conn = new NpgsqlConnection(_options.ConnectionString);
        await conn.OpenAsync(cancellationToken);

        // Capture every NOTIFY on this connection. Handler is called from Npgsql's background
        // reader; we only enqueue the id and let the iterator do the SELECT to keep the handler
        // non-blocking.
        conn.Notification += (_, e) =>
        {
            if (long.TryParse(e.Payload, out var id))
                pending.Writer.TryWrite(id);
        };

        // LISTEN first — anything notified after this point ends up in the channel.
        await using (var listenCmd = new NpgsqlCommand($"LISTEN \"{_options.NotifyChannel}\"", conn))
            await listenCmd.ExecuteNonQueryAsync(cancellationToken);

        // Snapshot current head so we can bound the catch-up read and dedupe against late
        // notifications for rows already in catch-up.
        long currentMax;
        await using (var maxCmd = new NpgsqlCommand(
            $"SELECT COALESCE(MAX(id), 0) FROM {_options.EventsTable}", conn))
        {
            currentMax = (long)(await maxCmd.ExecuteScalarAsync(cancellationToken))!;
        }

        var startFrom = from ?? currentMax;   // null = tail-only (start after current head)
        long lastYielded = startFrom;

        // Catch-up phase: select committed events between (startFrom, currentMax].
        if (startFrom < currentMax)
        {
            await foreach (var (id, evt) in QueryRangeAsync(conn, startFrom, currentMax, cancellationToken))
            {
                yield return evt;
                lastYielded = id;
            }
        }

        // Tail phase: drain notifications, fetch any new rows, yield.
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!pending.Reader.TryRead(out var notifiedId))
            {
                // Drive Npgsql's notification dispatch — fires the Notification handler above
                // for any NOTIFYs received since the last call. Returns when one arrives or
                // when the token cancels.
                try { await conn.WaitAsync(cancellationToken); }
                catch (OperationCanceledException) { yield break; }
                if (!pending.Reader.TryRead(out notifiedId)) continue;
            }

            if (notifiedId <= lastYielded) continue;   // already yielded via catch-up

            // Fetch every row from lastYielded+1 up through notifiedId — coalesced notifications
            // are handled by this gap fill.
            await foreach (var (id, evt) in QueryRangeAsync(conn, lastYielded, notifiedId, cancellationToken))
            {
                yield return evt;
                lastYielded = id;
            }
        }
    }

    private async IAsyncEnumerable<(long Id, WorkflowEvent Event)> QueryRangeAsync(
        NpgsqlConnection conn,
        long after,
        long upToInclusive,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            $@"SELECT id, event_json
                 FROM {_options.EventsTable}
                WHERE id > @after AND id <= @upTo
             ORDER BY id ASC",
            conn);
        cmd.Parameters.AddWithValue("after", after);
        cmd.Parameters.AddWithValue("upTo", upToInclusive);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var streamId = reader.GetInt64(0);
            var json = reader.GetString(1);
            var evt = JsonSerializer.Deserialize<WorkflowEvent>(json, WorkflowJson.Options)
                ?? throw new InvalidOperationException(
                    $"Event row id={streamId} deserialized to null.");
            yield return (streamId, evt);
        }
    }
}
