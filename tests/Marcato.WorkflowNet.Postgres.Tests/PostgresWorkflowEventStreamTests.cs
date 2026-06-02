using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Marcato.WorkflowNet.Postgres;
using Xunit;

namespace Marcato.WorkflowNet.Postgres.Tests;

/// <summary>
/// Integration tests for <see cref="PostgresWorkflowEventStream"/>'s LISTEN/NOTIFY path. Runs
/// against the shared Postgres container; each test uses a unique instance id to stay isolated.
/// </summary>
[Collection("Postgres")]
public sealed class PostgresWorkflowEventStreamTests
{
    private readonly PostgresFixture _fx;
    public PostgresWorkflowEventStreamTests(PostgresFixture fx) => _fx = fx;

    private static string NewInstanceId([System.Runtime.CompilerServices.CallerMemberName] string caller = "")
        => $"{caller}-{Guid.NewGuid():N}";

    [Fact]
    public async Task Append_Then_TailSubscriber_ReceivesEventViaNotify()
    {
        var log = new PostgresWorkflowEventLog(_fx.Options);
        var stream = new PostgresWorkflowEventStream(_fx.Options);
        var id = NewInstanceId();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var received = new List<string>();

        var consumer = Task.Run(async () =>
        {
            await foreach (var evt in stream.SubscribeAsync(cancellationToken: cts.Token))
            {
                if (evt.WorkflowInstanceId == id)
                {
                    received.Add(evt.WorkflowInstanceId);
                    cts.Cancel();
                }
            }
        });

        // Give the LISTEN time to register on its own connection before we append.
        await Task.Delay(200);
        await log.AppendAsync(MakeEvent(id));

        await SafelyAwait(consumer);
        received.Should().ContainSingle();
    }

    [Fact]
    public async Task Subscribe_WithFromPosition_YieldsPreExistingEvents_AsCatchUp()
    {
        var log = new PostgresWorkflowEventLog(_fx.Options);
        var stream = new PostgresWorkflowEventStream(_fx.Options);
        var id = NewInstanceId();

        // Pre-existing rows; from=0 means "give me everything from the beginning of the log."
        await log.AppendAsync(MakeEvent(id));
        await log.AppendAsync(MakeEvent(id));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var matched = 0;

        var consumer = Task.Run(async () =>
        {
            await foreach (var evt in stream.SubscribeAsync(from: 0, cancellationToken: cts.Token))
            {
                if (evt.WorkflowInstanceId == id)
                {
                    matched++;
                    if (matched == 2) cts.Cancel();
                }
            }
        });

        await SafelyAwait(consumer);
        matched.Should().Be(2);
    }

    private static WorkflowStartedEvent MakeEvent(string id) => new()
    {
        WorkflowInstanceId = id,
        WorkflowName = "demo",
        InitialData = new Dictionary<string, object>()
    };

    private static async Task SafelyAwait(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (OperationCanceledException) { }
    }
}
