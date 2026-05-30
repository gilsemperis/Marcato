using System;
using System.Threading.Tasks;
using Marcato.WorkflowNet.Postgres;
using Testcontainers.PostgreSql;
using Xunit;

namespace Marcato.WorkflowNet.Postgres.Tests;

/// <summary>
/// xUnit collection fixture: spins up one Postgres container for the entire test assembly,
/// runs the schema migration once, and hands out the connection string. Each test isolates
/// itself by using a unique instance id (no shared rows). Requires Docker on the host.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:16-alpine")
        .WithDatabase("marcato_test")
        .WithUsername("marcato")
        .WithPassword("marcato")
        .Build();

    public PostgresStoreOptions Options { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        Options = new PostgresStoreOptions { ConnectionString = _container.GetConnectionString() };
        await PostgresSchema.EnsureCreatedAsync(Options);
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

[CollectionDefinition("Postgres")]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture> { }
