using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using WeekendPlanner;
using Marcato.WorkflowNet;

Console.OutputEncoding = System.Text.Encoding.UTF8;

PrintBanner();

var client = new OpenMeteoClient();

// Two shortlists, both scored on live weather. Mid-year the northern hemisphere is warm
// (the Mediterranean reliably clears the bar → GO) while Patagonia is deep in winter
// (reliably falls short → STAY) — so the two scenarios exercise both decision branches on
// real forecasts. The Patagonian names are unambiguous, so the geocoder resolves them
// correctly (cities like "Queenstown" match the wrong hemisphere).
await RunScenario("1 — Mediterranean shortlist", new[] { "Lisbon", "Palermo", "Athens" }, client);
await RunScenario("2 — Patagonian shortlist", new[] { "Ushuaia", "Bariloche", "Punta Arenas" }, client);

Console.WriteLine();

// ── Scenario runner ─────────────────────────────────────────────────────────

static async Task RunScenario(string label, string[] cities, OpenMeteoClient client)
{
    Console.WriteLine();
    Console.WriteLine($"┌─ Scenario {label} {"─".PadRight(Math.Max(0, 52 - label.Length), '─')}");
    Console.WriteLine($"│  Candidates: {string.Join(", ", cities)}");
    Console.WriteLine("│  (forecasts fetched concurrently — watch the timestamps)");
    Console.WriteLine("│");

    var serviceProvider = new SampleServiceProvider(new LiveLoggerFactory());
    var workflow = WeekendPlannerWorkflow.Build(cities, client);
    var engine = new WorkflowEngine(serviceProvider: serviceProvider);

    var instanceId = $"trip-{Guid.NewGuid():N}"[..12];
    var instance = engine.CreateInstance(workflow, instanceId,
        new Dictionary<string, object> { ["candidateCities"] = cities });

    var sw = Stopwatch.StartNew();
    await engine.ExecuteToCompletion(instance);
    sw.Stop();

    Console.WriteLine("│");
    Console.WriteLine($"│  Completed in {sw.ElapsedMilliseconds} ms — {cities.Length} forecasts fetched in parallel,");
    Console.WriteLine($"│  not back-to-back. Status: {instance.Status}.");
    Console.WriteLine($"└{"─".PadRight(64, '─')}");
}

static void PrintBanner()
{
    Console.WriteLine();
    Console.WriteLine("╔══════════════════════════════════════════════════════════════════╗");
    Console.WriteLine("║        Weekend Getaway Planner — Marcato Orchestration Demo       ║");
    Console.WriteLine("╠══════════════════════════════════════════════════════════════════╣");
    Console.WriteLine("║  One workflow definition, real Open-Meteo API calls:             ║");
    Console.WriteLine("║    • Fork — fetch every city's forecast concurrently             ║");
    Console.WriteLine("║    • and-join — merge the forecasts into one token               ║");
    Console.WriteLine("║    • Decision — recommend the trip, or suggest staying home      ║");
    Console.WriteLine("║                                                                  ║");
    Console.WriteLine("║  Use case: orchestrate independent API calls for max parallelism ║");
    Console.WriteLine("║  (no human in the loop, nothing to persist — just re-run on fail)║");
    Console.WriteLine("╚══════════════════════════════════════════════════════════════════╝");
}

// ── Logging infrastructure ────────────────────────────────────────────────────
//
// A live, timestamped console logger (rather than collect-then-print) so the
// interleaving of the concurrent forecast calls is visible as it happens.
// Framework and routing-activity categories are filtered out to keep the
// business narrative clean.

file sealed class LiveLoggerFactory : ILoggerFactory
{
    public void AddProvider(ILoggerProvider provider) { }

    public ILogger CreateLogger(string categoryName) =>
        IsFrameworkCategory(categoryName) ? NullLogger.Instance : new LiveLogger();

    private static bool IsFrameworkCategory(string name) =>
        name.Contains('.') || name is
            "EndActivity" or "AndSplitActivity" or "AndJoinActivity" or
            "XorSplitActivity" or "XorJoinActivity" or "PassthroughActivity" or "RepeatConditionActivity";

    public void Dispose() { }
}

file sealed class LiveLogger : ILogger
{
    private static readonly object Gate = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (logLevel < LogLevel.Information) return;
        var line = $"│  {DateTime.Now:HH:mm:ss.fff}  {formatter(state, exception)}";
        lock (Gate) Console.WriteLine(line);
    }
}

file sealed class NullLogger : ILogger
{
    public static readonly NullLogger Instance = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => false;
    public void Log<TState>(LogLevel l, EventId e, TState s, Exception? ex, Func<TState, Exception?, string> f) { }
}

file sealed class SampleServiceProvider(ILoggerFactory loggerFactory) : IServiceProvider
{
    public object? GetService(Type serviceType) =>
        serviceType == typeof(ILoggerFactory) ? loggerFactory : null;
}
