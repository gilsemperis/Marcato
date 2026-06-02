using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Marcato.PetriNet;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Marcato.WorkflowNet.Tests;

/// <summary>
/// A decision is first-match-wins: when more than one branch guard is true the token is routed to
/// the first matching branch only (never fanned down several), and the engine logs a warning that
/// the guards are not mutually exclusive.
/// </summary>
public class DecisionFirstMatchTests
{
    // Records its Id on the token so we can see which branch(es) executed.
    private sealed class MarkActivity : Activity
    {
        public MarkActivity(string id) => Id = id;
        public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
        {
            var result = CopyData(incomingToken);
            result.SetValue($"ran:{Id}", true);
            return Task.FromResult(result);
        }
    }

    // Two branches whose guards BOTH match the given data (priority == "high" satisfies both).
    private static WorkflowNet TwoOverlappingBranches() =>
        new ActivityWorkflowBuilder("first-match")
            .Decision("route", d => d
                .Then(data => (string)data["priority"] == "high",
                    a => a.Activity(new MarkActivity("branch-A")))
                .Then(data => data.ContainsKey("priority"),
                    b => b.Activity(new MarkActivity("branch-B"))))
            .Build();

    private static async Task<List<string>> CompletedActivityIds(InMemoryWorkflowEventLog log, string instanceId) =>
        (await log.ReadInstanceAsync(instanceId))
            .OfType<TransitionCompletedEvent>()
            .Select(e => e.ActivityId)
            .ToList();

    [Fact]
    public async Task OverlappingGuards_RouteToFirstBranchOnly()
    {
        var store = new InMemoryWorkflowEventLog();
        var engine = new WorkflowEngine(eventLog: store);

        var instance = engine.CreateInstance(TwoOverlappingBranches(), "ov-1",
            new Dictionary<string, object> { ["priority"] = "high" });
        await engine.ExecuteToCompletion(instance);

        var ran = await CompletedActivityIds(store, "ov-1");
        ran.Should().Contain("branch-A");
        ran.Should().NotContain("branch-B");   // second matching branch is NOT taken
        instance.Status.Should().Be(WorkflowInstanceStatus.Completed);
    }

    [Fact]
    public async Task OverlappingGuards_LogsNotMutuallyExclusiveWarning()
    {
        var logs = new CapturingLoggerFactory();
        var store = new InMemoryWorkflowEventLog();
        var engine = new WorkflowEngine(
            serviceProvider: new LoggerOnlyServiceProvider(logs),
            eventLog: store);

        var instance = engine.CreateInstance(TwoOverlappingBranches(), "ov-2",
            new Dictionary<string, object> { ["priority"] = "high" });
        await engine.ExecuteToCompletion(instance);

        logs.Entries.Should().ContainSingle(e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("route") &&
            e.Message.Contains("not mutually exclusive"));
    }

    [Fact]
    public async Task NonOverlappingGuards_RunWithoutWarning()
    {
        var logs = new CapturingLoggerFactory();
        var store = new InMemoryWorkflowEventLog();
        var engine = new WorkflowEngine(
            serviceProvider: new LoggerOnlyServiceProvider(logs),
            eventLog: store);

        // Only the second branch matches for priority == "low" — guards are disjoint.
        var net = new ActivityWorkflowBuilder("disjoint")
            .Decision("route", d => d
                .Then(data => (string)data["priority"] == "high",
                    a => a.Activity(new MarkActivity("branch-A")))
                .Then(data => (string)data["priority"] == "low",
                    b => b.Activity(new MarkActivity("branch-B"))))
            .Build();

        var instance = engine.CreateInstance(net, "dj-1",
            new Dictionary<string, object> { ["priority"] = "low" });
        await engine.ExecuteToCompletion(instance);

        var ran = await CompletedActivityIds(store, "dj-1");
        ran.Should().Contain("branch-B");
        ran.Should().NotContain("branch-A");
        logs.Entries.Should().NotContain(e => e.Level == LogLevel.Warning);
    }

    // ── Minimal log-capturing infrastructure ──────────────────────────────────
    private sealed record LogEntry(LogLevel Level, string Message);

    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        public ConcurrentBag<LogEntry> Entries { get; } = new();
        public void AddProvider(ILoggerProvider provider) { }
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Entries);
        public void Dispose() { }
    }

    private sealed class CapturingLogger(ConcurrentBag<LogEntry> sink) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => sink.Add(new LogEntry(logLevel, formatter(state, exception)));
    }

    private sealed class LoggerOnlyServiceProvider(ILoggerFactory factory) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(ILoggerFactory) ? factory : null;
    }
}
