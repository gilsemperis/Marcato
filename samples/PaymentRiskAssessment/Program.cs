using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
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

    var workflow = BuildWorkflow(riskLevel, mfaApproveOn);
    var eventStore = new InMemoryWorkflowEventStore();
    var engine = new WorkflowEngine(eventStore: eventStore);
    var instance = engine.CreateInstance(workflow, request["transactionId"].ToString(), request);

    var sw = Stopwatch.StartNew();
    await engine.ExecuteToCompletion(instance);
    sw.Stop();

    // Print filtered execution log (skip internal engine bookkeeping lines)
    foreach (var entry in instance.ExecutionLog.Where(IsActivityEntry))
        Console.WriteLine($"│  {entry}");

    // Outcome summary
    Console.WriteLine("│");
    var statusLine = BuildOutcomeLine(instance, request);
    Console.WriteLine($"│  {statusLine}");
    Console.WriteLine($"│  Elapsed: {sw.ElapsedMilliseconds} ms   Steps: {CountSteps(eventStore, request["transactionId"].ToString()!)}");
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

static bool IsActivityEntry(string entry) =>
    // Exclude the engine's own bookkeeping log lines
    !entry.Contains("Workflow instance created") &&
    !entry.Contains("Executing activity:") &&
    !entry.Contains("Activity completed:") &&
    !entry.Contains("Workflow completed");

static string BuildOutcomeLine(VibeWorkflow.WorkflowNet.WorkflowInstance instance, Dictionary<string, object> _)
{
    var log = string.Join(" ", instance.ExecutionLog);

    if (instance.Status == VibeWorkflow.WorkflowNet.WorkflowInstanceStatus.Failed)
        return $"Result: FAILED — {instance.Error?.Message}";

    bool approved = log.Contains("Approved — AUTH-") || log.Contains("Gateway response: Approved");
    bool declined = log.Contains("Declining transaction");
    bool stepUp   = log.Contains("step-up auth verified");
    bool review   = log.Contains("Queued for async fraud review");

    if (approved && stepUp)  return "Result: APPROVED  (step-up MFA verified)";
    if (approved && review)  return "Result: APPROVED  (queued for async fraud review)";
    if (approved)            return "Result: APPROVED  (low-risk fast path)";
    if (declined)            return "Result: DECLINED";
    return                          "Result: UNKNOWN";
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
