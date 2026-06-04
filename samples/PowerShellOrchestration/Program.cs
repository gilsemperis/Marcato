using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Microsoft.Extensions.Logging;
using Marcato.WorkflowNet;
using Marcato.WorkflowNet.PowerShell;

Console.OutputEncoding = System.Text.Encoding.UTF8;

// Spike: a workflow whose steps are PowerShell scriptblocks. The fork runs three scripts on
// separate runspaces concurrently; their outputs join into one token; a step assesses the result;
// a decision routes on it. Durability is off (in-memory event log, no snapshots) — this is the
// orchestration / max-parallelism use case wearing a PowerShell hat.

PrintBanner();

using var pool = new ScriptRunspacePool(maxConcurrency: 4);

// Each gather step sleeps 800ms then emits its own (disjoint) keys, including the runspace thread
// and a timestamp so we can see the three ran at once rather than back-to-back.
static string Gather(string key, int value) => $@"
    Start-Sleep -Milliseconds 800
    @{{ {key}        = {value}
       {key}_thread = [System.Threading.Thread]::CurrentThread.ManagedThreadId
       {key}_at     = (Get-Date).ToString('HH:mm:ss.fff') }}";

var workflow = new ActivityWorkflowBuilder("ps-health-check")
    .Fork(f => f
        .Branch(b => b.Activity(new ScriptBlockActivity("cpu",  Gather("cpu", 42), pool)))
        .Branch(b => b.Activity(new ScriptBlockActivity("mem",  Gather("mem", 71), pool)))
        .Branch(b => b.Activity(new ScriptBlockActivity("disk", Gather("disk", 88), pool))))
    .Activity(new ScriptBlockActivity("assess", @"
        $worst  = [Math]::Max([Math]::Max($data['cpu'], $data['mem']), $data['disk'])
        $status = if ($worst -gt 80) { 'alert' } else { 'ok' }
        @{ worst = $worst; status = $status }", pool))
    .Decision("triage", d => d
        .Then(data => (string)data["status"] == "alert",
            a => a.Activity(new ScriptBlockActivity("alert", @"
                Write-Information ""health degraded (worst=$($data['worst'])) — paging on-call""
                @{ action = 'paged-oncall' }", pool)))
        .Else(ok => ok.Activity(new ScriptBlockActivity("ok", @"
                Write-Information 'all healthy'
                @{ action = 'logged' }", pool))))
    .Build();

var eventLog = new InMemoryWorkflowEventLog();
var engine = new WorkflowEngine(
    serviceProvider: new SampleServiceProvider(new ConsoleLoggerFactory()),
    eventLog: eventLog);

var instance = engine.CreateInstance(workflow, "health-1");

var sw = Stopwatch.StartNew();
await engine.ExecuteToCompletion(instance);
sw.Stop();

// The End activity carries the fully-merged token.
var final = (await eventLog.ReadInstanceAsync("health-1"))
    .OfType<TransitionCompletedEvent>().Last().OutputData;

Console.WriteLine();
Console.WriteLine("─ gathered concurrently ─────────────────────────────");
foreach (var k in new[] { "cpu", "mem", "disk" })
    Console.WriteLine($"  {k,-4} = {final[k],-3}  (thread {final[$"{k}_thread"]}, at {final[$"{k}_at"]})");
Console.WriteLine($"  worst={final["worst"]}  status={final["status"]}  action={final["action"]}");
Console.WriteLine();
Console.WriteLine($"  elapsed {sw.ElapsedMilliseconds} ms — three 800ms scripts ran in parallel,");
Console.WriteLine($"  not ~2400ms back-to-back. Status: {instance.Status}.");
Console.WriteLine();

static void PrintBanner()
{
    Console.WriteLine();
    Console.WriteLine("╔══════════════════════════════════════════════════════════════════╗");
    Console.WriteLine("║     PowerShell Orchestration — ScriptBlockActivity spike         ║");
    Console.WriteLine("╠══════════════════════════════════════════════════════════════════╣");
    Console.WriteLine("║  Workflow steps are PowerShell scriptblocks. A fork runs three   ║");
    Console.WriteLine("║  on separate runspaces concurrently; outputs join into one       ║");
    Console.WriteLine("║  token; a decision routes on the assessed result.                ║");
    Console.WriteLine("╚══════════════════════════════════════════════════════════════════╝");
}

// ── Logging: show user-activity output, mute engine/routing chatter ────────────

file sealed class ConsoleLoggerFactory : ILoggerFactory
{
    public void AddProvider(ILoggerProvider provider) { }
    public ILogger CreateLogger(string categoryName) =>
        IsFramework(categoryName) ? NullLogger.Instance : new ConsoleLogger();
    private static bool IsFramework(string n) =>
        n.Contains('.') || n is
            "EndActivity" or "AndSplitActivity" or "AndJoinActivity" or
            "XorSplitActivity" or "XorJoinActivity" or "PassthroughActivity" or "RepeatConditionActivity";
    public void Dispose() { }
}

file sealed class ConsoleLogger : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (logLevel >= LogLevel.Information)
            Console.WriteLine($"  {formatter(state, exception)}");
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
