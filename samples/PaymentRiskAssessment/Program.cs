using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PaymentRiskAssessment;
using VibeWorkflow.WorkflowNet;

Console.OutputEncoding = System.Text.Encoding.UTF8;

PrintBanner();

// ── Scenario definitions ──────────────────────────────────────────────────────

await RunScenario(
    label:        "1 — Low-Risk Transaction",
    description:  "$45.00 · Acme Coffee Shop · trusted device",
    request: new()
    {
        ["transactionId"] = "TXN-2026-001",
        ["userId"]        = "user-alice",
        ["amount"]        = 45.00m,
        ["merchantId"]    = "merch-acme-coffee",
        ["deviceId"]      = "dev-trusted-001",
        ["ipAddress"]     = "203.0.113.10"
    },
    riskLevel:       RiskLevel.Low,
    mfaApproveOn:   -1);   // MFA not reached

await RunScenario(
    label:        "2 — Medium-Risk Transaction",
    description:  "$750.00 · TechGadgets.io · unknown device · amount above 30-day avg",
    request: new()
    {
        ["transactionId"] = "TXN-2026-002",
        ["userId"]        = "user-bob",
        ["amount"]        = 750.00m,
        ["merchantId"]    = "merch-techgadgets",
        ["deviceId"]      = "dev-unknown-99f",
        ["ipAddress"]     = "198.51.100.42"
    },
    riskLevel:       RiskLevel.Medium,
    mfaApproveOn:   -1);

await RunScenario(
    label:        "3 — High-Risk Transaction (MFA Approved)",
    description:  "$8,500.00 · FXTrader Pro · suspicious device · velocity flag raised",
    request: new()
    {
        ["transactionId"] = "TXN-2026-003",
        ["userId"]        = "user-carol",
        ["amount"]        = 8_500.00m,
        ["merchantId"]    = "merch-fxtrader",
        ["deviceId"]      = "dev-suspicious-x77",
        ["ipAddress"]     = "198.51.100.89"
    },
    riskLevel:       RiskLevel.High,
    mfaApproveOn:   2);    // user responds on 2nd poll

await RunScenario(
    label:        "4 — High-Risk Transaction (MFA Times Out)",
    description:  "$12,000.00 · LuxuryGoods Ltd · suspicious device · velocity flag raised",
    request: new()
    {
        ["transactionId"] = "TXN-2026-004",
        ["userId"]        = "user-dave",
        ["amount"]        = 12_000.00m,
        ["merchantId"]    = "merch-luxurygoods",
        ["deviceId"]      = "dev-suspicious-z99",
        ["ipAddress"]     = "192.0.2.201"
    },
    riskLevel:       RiskLevel.High,
    mfaApproveOn:   -1);   // user never responds → decline after 3 polls

PrintStateMachineComparison();

// ── Helpers ───────────────────────────────────────────────────────────────────

static async Task RunScenario(
    string label,
    string description,
    Dictionary<string, object> request,
    RiskLevel riskLevel,
    int mfaApproveOn)
{
    Console.WriteLine();
    Console.WriteLine($"┌─ Scenario {label} {"─".PadRight(55 - label.Length, '─')}");
    Console.WriteLine($"│  {description}");
    Console.WriteLine("│");

    var logMessages = new List<string>();
    var loggerFactory = new ScenarioLoggerFactory(logMessages);
    var serviceProvider = new ScenarioServiceProvider(loggerFactory);

    var workflow = BuildWorkflow(riskLevel, mfaApproveOn);
    var eventStore = new InMemoryWorkflowEventStore();
    var engine = new WorkflowEngine(serviceProvider: serviceProvider, eventStore: eventStore);
    var instanceId = request["transactionId"].ToString()!;
    var instance = engine.CreateInstance(workflow, instanceId, request);

    var sw = Stopwatch.StartNew();
    await engine.ExecuteToCompletion(instance);
    sw.Stop();

    // Print activity log messages
    foreach (var entry in logMessages)
        Console.WriteLine($"│  {entry}");

    // Outcome summary
    Console.WriteLine("│");
    var statusLine = BuildOutcomeLine(instance, eventStore, instanceId);
    Console.WriteLine($"│  {statusLine}");
    Console.WriteLine($"│  Elapsed: {sw.ElapsedMilliseconds} ms   Steps: {CountSteps(eventStore, instanceId)}");
    Console.WriteLine($"└{"─".PadRight(65, '─')}");
}

static WorkflowNet BuildWorkflow(RiskLevel level, int mfaApproveOn)
{
    return new PaymentRiskWorkflow(
        fraudService:        new SimulatedFraudDetectionService(level),
        analyticsService:    new SimulatedBehavioralAnalyticsService(level),
        fingerprintService:  new SimulatedDeviceFingerprintService(level),
        geoService:          new SimulatedGeolocationService(level),
        mfaService:          new SimulatedMfaService(mfaApproveOn),
        paymentGateway:      new SimulatedPaymentGateway(),
        notificationService: new SimulatedNotificationService(),
        riskModelService:    new SimulatedRiskModelService()
    ).Build();
}

static string BuildOutcomeLine(
    VibeWorkflow.WorkflowNet.WorkflowInstance instance,
    InMemoryWorkflowEventStore eventStore,
    string instanceId)
{
    // An unhandled activity exception now ends in Compensated / CompensationFailed (the engine
    // rolls the workflow back), while Failed still covers deadlock. Treat all three as failures.
    if (instance.Status is VibeWorkflow.WorkflowNet.WorkflowInstanceStatus.Failed
        or VibeWorkflow.WorkflowNet.WorkflowInstanceStatus.Compensated
        or VibeWorkflow.WorkflowNet.WorkflowInstanceStatus.CompensationFailed)
        return $"Result: FAILED ({instance.Status}) — {instance.Error?.Message}";

    var events = eventStore.LoadAsync(instanceId).GetAwaiter().GetResult();
    var transitions = events.OfType<VibeWorkflow.WorkflowNet.TransitionCompletedEvent>().ToList();

    var finalOutput = transitions
        .LastOrDefault(e => e.OutputData.ContainsKey("transactionStatus"))?.OutputData;
    var status = finalOutput?.GetValueOrDefault("transactionStatus")?.ToString();

    bool stepUp = transitions.Any(e =>
        e.OutputData.TryGetValue("stepUpAuthUsed", out var v) && v is true);
    bool asyncReview = transitions.Any(e =>
        e.ActivityType == nameof(QueueAsyncReviewActivity));

    if (status == "Approved" && stepUp)       return "Result: APPROVED  (step-up MFA verified)";
    if (status == "Approved" && asyncReview)  return "Result: APPROVED  (queued for async fraud review)";
    if (status == "Approved")                 return "Result: APPROVED  (low-risk fast path)";
    if (status == "Declined")                 return "Result: DECLINED";
    return                                           "Result: UNKNOWN";
}

static int CountSteps(InMemoryWorkflowEventStore store, string instanceId)
{
    var events = store.LoadAsync(instanceId).GetAwaiter().GetResult();
    return events.OfType<VibeWorkflow.WorkflowNet.TransitionCompletedEvent>().Count();
}

static void PrintBanner()
{
    Console.WriteLine();
    Console.WriteLine("╔══════════════════════════════════════════════════════════════════╗");
    Console.WriteLine("║         Payment Risk Assessment — VibeWorkflow Demo              ║");
    Console.WriteLine("╠══════════════════════════════════════════════════════════════════╣");
    Console.WriteLine("║  A single workflow definition handles four distinct risk paths:  ║");
    Console.WriteLine("║    • parallel 4-way fan-out (fraud / behavioral / device / geo) ║");
    Console.WriteLine("║    • 3-branch risk routing decision                             ║");
    Console.WriteLine("║    • MFA retry loop (high-risk path only)                       ║");
    Console.WriteLine("║    • nested approve/decline decision on MFA outcome              ║");
    Console.WriteLine("║    • parallel post-transaction housekeeping                     ║");
    Console.WriteLine("╚══════════════════════════════════════════════════════════════════╝");
}

static void PrintStateMachineComparison()
{
    Console.WriteLine();
    Console.WriteLine("┌─ State Machine Comparison ─────────────────────────────────────────┐");
    Console.WriteLine("│                                                                      │");
    Console.WriteLine("│  Tracking the parallel join for 4 concurrent checks alone requires  │");
    Console.WriteLine("│  2^4 = 16 intermediate states (which services have responded).      │");
    Console.WriteLine("│  Adding a 5th check: 2^5 = 32 states — for a single fork/join.     │");
    Console.WriteLine("│                                                                      │");
    Console.WriteLine("│  MFA retry loop: 3 attempts × 3 outcomes = 9 additional states,    │");
    Console.WriteLine("│  each with transitions to the approve/decline decision.              │");
    Console.WriteLine("│                                                                      │");
    Console.WriteLine("│  The final parallel fork adds another 4 composite states.           │");
    Console.WriteLine("│                                                                      │");
    Console.WriteLine("│  State machine estimate: ~50 states, ~90 explicit transitions.      │");
    Console.WriteLine("│  Every new risk signal doubles the join-wait state count.           │");
    Console.WriteLine("│                                                                      │");
    Console.WriteLine("│  VibeWorkflow definition: PaymentRiskWorkflow.cs — 68 lines,       │");
    Console.WriteLine("│  0 explicit intermediate states, 0 \"which services responded\"      │");
    Console.WriteLine("│  tracking variables.                                                │");
    Console.WriteLine("│                                                                      │");
    Console.WriteLine("└──────────────────────────────────────────────────────────────────────┘");
    Console.WriteLine();
}

// ── Logging infrastructure ────────────────────────────────────────────────────

file class ScenarioLoggerFactory(List<string> messages) : ILoggerFactory
{
    public void AddProvider(ILoggerProvider provider) { }
    public ILogger CreateLogger(string categoryName) => new ScenarioLogger(messages);
    public void Dispose() { }
}

file class ScenarioLogger(List<string> messages) : ILogger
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

file class ScenarioServiceProvider(ILoggerFactory loggerFactory) : IServiceProvider
{
    public object? GetService(Type serviceType) =>
        serviceType == typeof(ILoggerFactory) ? loggerFactory : null;
}
