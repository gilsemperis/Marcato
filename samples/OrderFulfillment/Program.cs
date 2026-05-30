using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OrderFulfillment;
using Marcato.WorkflowNet;

Console.OutputEncoding = System.Text.Encoding.UTF8;

// ── Initial order data ────────────────────────────────────────────────────────

const string InstanceId = "ORD-2026-001";

var orderData = new Dictionary<string, object>
{
    ["orderId"]       = InstanceId,
    ["customerId"]    = "user-alice",
    ["customerEmail"] = "alice@example.com",
    ["quantity"]      = 3,
    ["totalAmount"]   = 299.00m,
    ["paymentToken"]  = "tok_visa_4242"
};

// ── Shared stores survive the simulated crash ─────────────────────────────────
// In production these would be external (Redis, SQL, Kafka).  Here we use
// in-memory implementations connected to both the "original" and "restarted"
// engine to simulate durable storage across process restarts.

var eventStore    = new InMemoryWorkflowEventLog();
var snapshotStore = new InMemorySnapshotStore();

PrintBanner(orderData);

// ─────────────────────────────────────────────────────────────────────────────
// PHASE 1 — Initial execution (crashes after step 2)
// ─────────────────────────────────────────────────────────────────────────────

Console.WriteLine();
Console.WriteLine("┌─ Phase 1: Initial Execution ──────────────────────────────────────────┐");
Console.WriteLine("│  Engine starts and runs the first two steps.                          │");
Console.WriteLine("│  After step 2 a snapshot is saved, then the process \"crashes\".        │");
Console.WriteLine("│");

var logMessages1 = new List<string>();
var engine1 = new WorkflowEngine(
    serviceProvider: new SampleServiceProvider(new SampleLoggerFactory(logMessages1)),
    eventLog:      eventStore,
    snapshotStore:   snapshotStore);

var workflowDef = new OrderFulfillmentWorkflow().Build();
var instance1   = engine1.CreateInstance(workflowDef, InstanceId, orderData);

// Run exactly two steps: ValidateOrder and ReserveInventory.
await engine1.StepInstance(instance1);   // ValidateOrder
await engine1.StepInstance(instance1);   // ReserveInventory

foreach (var msg in logMessages1)
    Console.WriteLine($"│  {msg}");

// Capture the current marking and persist it before "crashing".
var snapshot = engine1.CaptureSnapshot(instance1);
await snapshotStore.SaveAsync(snapshot);

var events1      = await eventStore.ReadInstanceAsync(InstanceId);
var completedIds = events1.OfType<TransitionCompletedEvent>().Where(IsUserActivity).Select(e => e.ActivityId).ToList();

Console.WriteLine("│");
Console.WriteLine($"│  Snapshot saved — {completedIds.Count} of 6 steps completed: {string.Join(", ", completedIds)}");
Console.WriteLine($"│  Token marking:   {DescribeMarking(snapshot)}");
Console.WriteLine("│");
Console.WriteLine("│  *** PROCESS CRASH SIMULATED — engine1 discarded ***");
Console.WriteLine($"└{"─".PadRight(73, '─')}┘");

// engine1 and instance1 go out of scope here — simulating process termination.
// The only surviving state is what was written to eventStore and snapshotStore.

// ─────────────────────────────────────────────────────────────────────────────
// PHASE 2 — Restart from snapshot (new engine, new instance, same stores)
// ─────────────────────────────────────────────────────────────────────────────

Console.WriteLine();
Console.WriteLine("┌─ Phase 2: Restart from Snapshot ──────────────────────────────────────┐");
Console.WriteLine("│  A brand-new engine loads the snapshot and reconstructs the instance. │");
Console.WriteLine("│  Execution resumes from step 3 — the first two steps are NOT re-run. │");
Console.WriteLine("│");

var loadedSnapshot = await snapshotStore.LoadLatestAsync(InstanceId)
    ?? throw new InvalidOperationException("No snapshot found — cannot restart.");

Console.WriteLine($"│  Snapshot loaded  — token at: {DescribeMarking(loadedSnapshot)}");
Console.WriteLine("│");

var logMessages2 = new List<string>();
var engine2 = new WorkflowEngine(
    serviceProvider: new SampleServiceProvider(new SampleLoggerFactory(logMessages2)),
    eventLog:      eventStore,
    snapshotStore:   snapshotStore);

// Rebuild the workflow definition (same topology, fresh object — mirrors what a
// real application does on process restart before loading the saved instance).
var workflowDef2  = new OrderFulfillmentWorkflow().Build();
var instance2     = engine2.RestartFromSnapshot(workflowDef2, loadedSnapshot);

await engine2.ExecuteToCompletion(instance2);

foreach (var msg in logMessages2)
    Console.WriteLine($"│  {msg}");

Console.WriteLine("│");

var events2   = await eventStore.ReadInstanceAsync(InstanceId);
var allSteps  = events2.OfType<TransitionCompletedEvent>().Where(IsUserActivity).ToList();
var afterSnap = allSteps.Skip(completedIds.Count).Select(e => e.ActivityId).ToList();

Console.WriteLine($"│  Steps completed after restart: {string.Join(", ", afterSnap)}");
Console.WriteLine($"│  Instance status:               {instance2.Status}");
Console.WriteLine("│");
Console.WriteLine($"│  Total steps across both runs: {allSteps.Count} of 6");
Console.WriteLine($"└{"─".PadRight(73, '─')}┘");

Console.WriteLine();

// ─────────────────────────────────────────────────────────────────────────────
// Helpers
// ─────────────────────────────────────────────────────────────────────────────

static bool IsUserActivity(TransitionCompletedEvent e) => e.ActivityType is not (
    "EndActivity" or "AndSplitActivity" or "AndJoinActivity" or
    "XorSplitActivity" or "XorJoinActivity" or "PassthroughActivity" or "RepeatConditionActivity");

static string DescribeMarking(WorkflowSnapshot snap)
{
    var populated = snap.Marking.Where(m => m.Tokens.Count > 0).ToList();
    if (!populated.Any()) return "(no tokens)";
    return string.Join(", ", populated.Select(m => $"place {m.PlaceId} ({m.Tokens.Count} token)"));
}

static void PrintBanner(Dictionary<string, object> order)
{
    Console.WriteLine();
    Console.WriteLine("╔══════════════════════════════════════════════════════════════════════╗");
    Console.WriteLine("║          Order Fulfillment — Workflow Restartability Demo           ║");
    Console.WriteLine("╠══════════════════════════════════════════════════════════════════════╣");
    Console.WriteLine("║  Demonstrates that a workflow survives a mid-execution crash.       ║");
    Console.WriteLine("║                                                                      ║");
    Console.WriteLine("║  Phase 1  Run steps 1-2, save snapshot, simulate crash.            ║");
    Console.WriteLine("║  Phase 2  New engine, load snapshot, run steps 3-6 to completion.  ║");
    Console.WriteLine("╚══════════════════════════════════════════════════════════════════════╝");
    Console.WriteLine();
    Console.WriteLine($"  Order   : {order["orderId"]}");
    Console.WriteLine($"  Customer: {order["customerId"]} <{order["customerEmail"]}>");
    Console.WriteLine($"  Items   : {order["quantity"]} × item,  total ${order["totalAmount"]:F2}");
}

// ── Logging infrastructure ────────────────────────────────────────────────────

file class SampleLoggerFactory(List<string> messages) : ILoggerFactory
{
    public void AddProvider(ILoggerProvider provider) { }

    // Only collect messages from user-defined activity loggers.
    // Engine/framework loggers use fully-qualified names (contain dots);
    // routing activities are filtered by their known type names.
    public ILogger CreateLogger(string categoryName) =>
        IsFrameworkCategory(categoryName) ? NullLogger.Instance : new SampleLogger(messages);

    private static bool IsFrameworkCategory(string name) =>
        name.Contains('.') || name is
            "EndActivity" or "AndSplitActivity" or "AndJoinActivity" or
            "XorSplitActivity" or "XorJoinActivity" or "PassthroughActivity" or "RepeatConditionActivity";

    public void Dispose() { }
}

file class NullLogger : ILogger
{
    public static readonly NullLogger Instance = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => false;
    public void Log<TState>(LogLevel l, EventId e, TState s, Exception? ex, Func<TState, Exception?, string> f) { }
}

file class SampleLogger(List<string> messages) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (logLevel >= LogLevel.Information)
            messages.Add(formatter(state, exception));
    }
}

file class SampleServiceProvider(ILoggerFactory loggerFactory) : IServiceProvider
{
    public object? GetService(Type serviceType) =>
        serviceType == typeof(ILoggerFactory) ? loggerFactory : null;
}
