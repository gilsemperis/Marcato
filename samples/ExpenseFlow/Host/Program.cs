using System.Collections.Generic;
using ExpenseFlow.Host;
using ExpenseFlow.Workflow;
using Marcato.WorkflowNet;
using Marcato.WorkflowNet.Kafka;
using Marcato.WorkflowNet.Postgres;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// ───────────────────────────────────────────────────────────────────────────────
// ExpenseFlow.Host — wires the workflow engine to Postgres (durable log + snapshots),
// Kafka (inbound resume + outbound publish), and a custom initiator consumer for
// new expense submissions. Long-running process; restart-safe — in-flight instances
// resume from snapshot when the host comes back up.
// ───────────────────────────────────────────────────────────────────────────────

var builder = Host.CreateApplicationBuilder(args);

// --- Configuration (env-friendly; defaults work inside the compose network) -------------------
var pgConn = builder.Configuration.GetConnectionString("Postgres")
    ?? "Host=postgres;Database=marcato;Username=marcato;Password=marcato";
var kafkaBootstrap = builder.Configuration["Kafka:BootstrapServers"] ?? "kafka:9092";

// --- Schema bootstrap so the host runs end-to-end without an out-of-band migration step ------
var pgOpts = new PostgresStoreOptions { ConnectionString = pgConn };
await PostgresSchema.EnsureCreatedAsync(pgOpts);

// --- Persistence + correlation/deadline tracking ----------------------------------------------
builder.Services.AddSingleton(pgOpts);
builder.Services.AddSingleton<IWorkflowEventLog, PostgresWorkflowEventLog>();
builder.Services.AddSingleton<ISnapshotStore, PostgresSnapshotStore>();
builder.Services.AddSingleton<ICorrelationStore, InMemoryCorrelationStore>();
builder.Services.AddSingleton<IDeadlineStore, InMemoryDeadlineStore>();
// Snapshot every step: the cost is dwarfed by the durability gain — a crash anywhere resumes
// from the most recent step's marking, no replay required.
builder.Services.AddSingleton<ISnapshotPolicy>(AlwaysSnapshotPolicy.Instance);

builder.Services.AddSingleton(sp => new WorkflowEngine(
    serviceProvider:  sp,
    eventLog:         sp.GetRequiredService<IWorkflowEventLog>(),
    snapshotStore:    sp.GetRequiredService<ISnapshotStore>(),
    snapshotPolicy:   sp.GetRequiredService<ISnapshotPolicy>(),
    correlationStore: sp.GetRequiredService<ICorrelationStore>(),
    deadlineStore:    sp.GetRequiredService<IDeadlineStore>()));

// --- Workflow registry: name -> WorkflowNet, looked up by inbox bridge + deadline poller ------
var workflowNet = ExpenseFlowWorkflow.Build();
builder.Services.AddSingleton<IWorkflowRegistry>(new InMemoryWorkflowRegistry().Register(workflowNet));

// --- Startup index rehydration ----------------------------------------------------------------
// Rebuilds the correlation + deadline indexes from durable snapshots BEFORE the inbox bridge and
// deadline poller start. The in-memory stores above are empty on a fresh process, so without this
// a manager-decision arriving after a host restart would resolve to nothing (silent no-op) and a
// parked deadline would never fire. Registered first so the host awaits its rehydrate pass before
// starting the consumers below.
builder.Services.AddSingleton(sp => new WorkflowIndexRehydrator(
    sp.GetRequiredService<ISnapshotStore>(),
    sp.GetRequiredService<ICorrelationStore>(),
    sp.GetRequiredService<IDeadlineStore>(),
    sp.GetService<ILoggerFactory>()?.CreateLogger<WorkflowIndexRehydrator>()));
builder.Services.AddHostedService<IndexRehydrationService>();

// --- Kafka publisher + inbox bridge for manager-decision resumes ------------------------------
var kafkaOpts = new KafkaConnectionOptions
{
    BootstrapServers = kafkaBootstrap,
    ClientId = "expenseflow-host"
};
builder.Services.AddSingleton(kafkaOpts);
builder.Services.AddSingleton<IMessagePublisher>(_ => new KafkaMessagePublisher(kafkaOpts));

var inboxOpts = new KafkaInboxOptions
{
    Connection = kafkaOpts,
    ConsumerGroup = "expenseflow-host-resume",
    Subscriptions = new List<KafkaInboxSubscription>
    {
        // expense.manager-decision messages carry the instance id in the Kafka key — the bridge's
        // default correlation source — and route to engine.Resume with messageType=manager-decision,
        // which matches the workflow's ReceiveOrTimeout subscription.
        new()
        {
            Topic        = Messages.Topics.ManagerDecision,
            MessageType  = Messages.MessageTypes.ManagerDecision,
            WorkflowName = ExpenseFlowWorkflow.WorkflowName
        }
    }
};
builder.Services.AddSingleton(inboxOpts);
builder.Services.AddHostedService<KafkaInboxBridge>();

// --- Deadline poller drives the manager-review timeout branch ---------------------------------
builder.Services.AddSingleton(new DeadlinePollerOptions
{
    // Tighter than default so the demo's 60s timeout actually fires near the deadline.
    PollInterval = System.TimeSpan.FromSeconds(2)
});
builder.Services.AddHostedService<DeadlinePoller>();

// --- Custom initiator consumer for expense.submitted ------------------------------------------
builder.Services.AddHostedService<ExpenseSubmittedConsumer>();

builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "HH:mm:ss ";
});

var host = builder.Build();
host.Services.GetRequiredService<ILogger<Program>>().LogInformation(
    "ExpenseFlow.Host starting — postgres={Pg}, kafka={Kafka}, timeout={Timeout}s",
    pgConn.Split(';')[0], kafkaBootstrap, Messages.ManagerReviewTimeout.TotalSeconds);

await host.RunAsync();
