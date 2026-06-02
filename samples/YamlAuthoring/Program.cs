using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;
using Marcato.WorkflowNet;
using Marcato.WorkflowNet.Serialization;
using YamlAuthoring;

Console.OutputEncoding = System.Text.Encoding.UTF8;

PrintBanner();

// ── 1. The ActivityRegistry: the name -> type allow-list ───────────────────────
// The loader will instantiate ONLY names registered here. A serialized definition is untrusted
// input, so it can never name an arbitrary type. Register<T>() keys the type under its class name;
// for activities with host-injected dependencies you'd pass a factory: Register("Name", () => ...).
var registry = new ActivityRegistry()
    .Register<LogActivity>()
    .Register<AssignActivity>()
    .Register<NotifyActivity>();

var loader = new WorkflowDefinitionLoader(registry);

// ── 2. Load the workflow from YAML (not from code) ─────────────────────────────
var yamlPath = Path.Combine(AppContext.BaseDirectory, "ticket-triage.yaml");
var yaml = File.ReadAllText(yamlPath);
var workflow = loader.Load(yaml);
Console.WriteLine($"Loaded '{workflow.Name}' from {Path.GetFileName(yamlPath)} — " +
                  $"{workflow.Transitions.Count()} transitions built from the definition.\n");

// ── 3. Run it against a few tickets — the decision routes on token data ─────────
RunTicket("TICK-001", priority: "high", tier: "gold");      // -> premium
RunTicket("TICK-002", priority: "high", tier: "standard");  // -> priority
RunTicket("TICK-003", priority: "low",  tier: "standard");  // -> standard

// ── 4. The allow-list is a security boundary ───────────────────────────────────
DemoUnregisteredActivityIsRejected(loader);

Console.WriteLine();
Console.WriteLine("Try it: edit ticket-triage.yaml (change a queue, add a branch, reorder steps)");
Console.WriteLine("and re-run — the behavior changes with no recompile.\n");

// ── Helpers ─────────────────────────────────────────────────────────────────

void RunTicket(string id, string priority, string tier)
{
    Console.WriteLine($"┌─ {id}  (priority={priority}, tier={tier}) {"─".PadRight(30, '─')}");

    var eventLog = new InMemoryWorkflowEventLog();
    var engine = new WorkflowEngine(
        serviceProvider: new SampleServiceProvider(new ConsoleLoggerFactory()),
        eventLog: eventLog);

    var instance = engine.CreateInstance(workflow, id, new Dictionary<string, object>
    {
        ["priority"] = priority,
        ["tier"] = tier,
    });

    engine.ExecuteToCompletion(instance).GetAwaiter().GetResult();

    var assignedQueue = eventLog.ReadInstanceAsync(id).GetAwaiter().GetResult()
        .OfType<TransitionCompletedEvent>()
        .LastOrDefault(e => e.OutputData.ContainsKey("assignedQueue"))?
        .OutputData["assignedQueue"];

    Console.WriteLine($"└─ result: {instance.Status}, queue = {assignedQueue}\n");
}

void DemoUnregisteredActivityIsRejected(WorkflowDefinitionLoader loaderToUse)
{
    Console.WriteLine("┌─ Security: an unregistered activity is refused ──────────────");

    // A hand-edited (or malicious) definition naming a type the host never allow-listed.
    const string tampered = """
        name: tampered
        steps:
          - activity: DeleteAllTheThingsActivity
            name: oops
        """;

    try
    {
        loaderToUse.Load(tampered);
        Console.WriteLine("│  (unexpected) the definition loaded");
    }
    catch (WorkflowDefinitionException ex)
    {
        Console.WriteLine($"│  rejected: {ex.Message}");
    }

    Console.WriteLine("└──────────────────────────────────────────────────────────────");
}

static void PrintBanner()
{
    Console.WriteLine();
    Console.WriteLine("╔══════════════════════════════════════════════════════════════════╗");
    Console.WriteLine("║          YAML Authoring — Marcato ActivityRegistry Demo          ║");
    Console.WriteLine("╠══════════════════════════════════════════════════════════════════╣");
    Console.WriteLine("║  The workflow is defined in ticket-triage.yaml and loaded at      ║");
    Console.WriteLine("║  runtime. Three generic activities are reused across steps, each  ║");
    Console.WriteLine("║  configured by its `with:` block. The ActivityRegistry maps the   ║");
    Console.WriteLine("║  names in the file to types — and refuses anything not on it.     ║");
    Console.WriteLine("╚══════════════════════════════════════════════════════════════════╝");
    Console.WriteLine();
}

// ── Logging infrastructure (shows only user-activity output) ───────────────────

file sealed class ConsoleLoggerFactory : ILoggerFactory
{
    public void AddProvider(ILoggerProvider provider) { }
    public ILogger CreateLogger(string categoryName) =>
        IsFrameworkCategory(categoryName) ? NullLogger.Instance : new ConsoleLogger();
    private static bool IsFrameworkCategory(string name) =>
        name.Contains('.') || name is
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
            Console.WriteLine($"│  {formatter(state, exception)}");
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
