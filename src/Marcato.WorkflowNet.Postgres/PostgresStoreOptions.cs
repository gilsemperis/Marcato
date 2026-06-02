namespace Marcato.WorkflowNet.Postgres;

/// <summary>
/// Configuration for the Postgres event and snapshot stores. One instance is shared by both
/// so they read from the same database, table prefix, and schema.
/// </summary>
public sealed class PostgresStoreOptions
{
    /// <summary>Npgsql connection string. Required.</summary>
    public required string ConnectionString { get; init; }

    /// <summary>
    /// Schema name where the tables live. Defaults to <c>public</c>. The schema must already
    /// exist — <see cref="PostgresSchema.EnsureCreatedAsync"/> creates the tables, not the schema.
    /// </summary>
    public string Schema { get; init; } = "public";

    /// <summary>
    /// Optional prefix for table names (e.g. <c>"marcato_"</c> → <c>marcato_workflow_events</c>).
    /// Lets multiple Marcato deployments share a database. Defaults to empty.
    /// </summary>
    public string TablePrefix { get; init; } = "";

    internal string EventsTable => $"{Schema}.{TablePrefix}workflow_events";
    internal string SnapshotsTable => $"{Schema}.{TablePrefix}workflow_snapshots";

    /// <summary>
    /// Postgres NOTIFY channel name the stream impl listens on. Kept in sync with the trigger
    /// defined in <c>PostgresSchema</c>; mirrors the table prefix so multiple deployments in the
    /// same database don't cross-notify.
    /// </summary>
    internal string NotifyChannel => $"{TablePrefix}workflow_events";
}
