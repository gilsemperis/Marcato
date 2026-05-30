using System;
using System.Threading;
using System.Threading.Tasks;
using ExpenseFlow.Cli;

// ───────────────────────────────────────────────────────────────────────────────
// ExpenseFlow.Cli — three roles in one binary. Each role is a separate process,
// run in its own terminal during the demo:
//
//   dotnet run --project samples/ExpenseFlow/Cli -- --role employee --employee alice --amount 1247.00 --description "Conf travel"
//   dotnet run --project samples/ExpenseFlow/Cli -- --role manager
//   dotnet run --project samples/ExpenseFlow/Cli -- --role audit
//
// Defaults assume compose's published ports (kafka on localhost:9092, postgres on localhost:5432);
// override via the relevant env vars when running against a different cluster.
// ───────────────────────────────────────────────────────────────────────────────

var role = ReadArg("--role") ?? "help";
// Compose exposes Kafka's EXTERNAL listener on 29092 so host-side processes don't collide with
// the in-compose listener on 9092 and don't need a /etc/hosts entry for "kafka".
var kafkaBootstrap = Environment.GetEnvironmentVariable("KAFKA_BOOTSTRAP_SERVERS") ?? "localhost:29092";

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    return role switch
    {
        "employee" => await EmployeeRole.RunAsync(
            kafkaBootstrap,
            employeeId:  ReadArg("--employee")    ?? "alice",
            amount:      decimal.Parse(ReadArg("--amount") ?? "750.00"),
            description: ReadArg("--description") ?? "expense report",
            cts.Token),

        "manager"  => await ManagerRole.RunAsync(kafkaBootstrap, cts.Token),

        "audit"    => await AuditRole.RunAsync(
            Environment.GetEnvironmentVariable("POSTGRES_CONNECTION_STRING")
                ?? "Host=localhost;Database=marcato;Username=marcato;Password=marcato",
            cts.Token),

        _ => PrintHelp()
    };
}
catch (OperationCanceledException)
{
    Console.WriteLine();
    Console.WriteLine("Interrupted — exiting cleanly.");
    return 0;
}

static string? ReadArg(string name)
{
    var args = Environment.GetCommandLineArgs();
    for (var i = 1; i < args.Length - 1; i++)
        if (args[i] == name) return args[i + 1];
    return null;
}

static int PrintHelp()
{
    Console.WriteLine("Usage: ExpenseFlow.Cli --role <employee|manager|audit> [options]");
    Console.WriteLine();
    Console.WriteLine("  employee  --employee <id> --amount <usd> --description <text>");
    Console.WriteLine("            Submits one expense report and waits for the outcome notification.");
    Console.WriteLine();
    Console.WriteLine("  manager   Subscribes to the manager-review queue; prompts for each submission.");
    Console.WriteLine();
    Console.WriteLine("  audit     Connects to Postgres and tails every workflow event in real time.");
    Console.WriteLine();
    Console.WriteLine("Env overrides:");
    Console.WriteLine("  KAFKA_BOOTSTRAP_SERVERS       (default: localhost:29092 — compose external listener)");
    Console.WriteLine("  POSTGRES_CONNECTION_STRING    (default: localhost / marcato / marcato)");
    return 1;
}
