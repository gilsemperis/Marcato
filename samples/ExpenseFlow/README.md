# ExpenseFlow — messaging-driven workflow demo

A small expense-approval workflow that exercises every messaging primitive in Marcato:
`Decision`, `ReceiveOrTimeout`, durable persistence via Postgres, Kafka-based fan-in/fan-out
between roles, and a live audit feed via Postgres `LISTEN`/`NOTIFY`.

The workflow:

```
[ValidateExpense]
       │
   amount > $500 ? ─── no ──▶ [AutoApprove] ─┐
       │ yes                                 │
       ▼                                     │
[PublishManagerReviewRequest]                │
       │                                     │
   ReceiveOrTimeout (60s)                    │
   ┌──────┴──────┐                           │
 on reply      on timeout                    │
   │              │                          │
 manager         [EscalateToVp]              │
 decision?         │                         │
   ├ approve → [SendToFinance]               │
   └ reject  → [RecordRejection]             │
       │                                     │
       └──────────────┬──────────────────────┘
                      ▼
              [PublishOutcome]
                      │
                     End
```

## Stack

| Service | Image | Purpose |
|---|---|---|
| `postgres` | `postgres:16-alpine` | Event log + snapshots (+ LISTEN/NOTIFY for audit) |
| `kafka` | `confluentinc/cp-kafka:7.7.1` (KRaft) | Messaging between workflow + role CLIs |
| `kafka-ui` | `provectuslabs/kafka-ui` | Web UI at http://localhost:8080 to inspect topics |
| `adminer` | `adminer` | Web UI at http://localhost:8081 to browse Postgres (event log + snapshots) |
| `host` | built from `Host/Dockerfile` | Workflow engine + Kafka inbox bridge + deadline poller |

The three role CLIs (`employee`, `manager`, `audit`) run **outside compose** in your terminal,
connecting to the exposed Kafka and Postgres ports. That keeps the demo realistic — they're
ordinary client processes that come and go independently of the long-lived host.

## Quick start

From the repo root:

```bash
# 1. Bring the stack up (Ctrl-C to stop; -v on down to wipe Postgres + Kafka volumes)
docker compose -f samples/ExpenseFlow/docker-compose.yml up --build

# 2. In a SECOND terminal: run the manager CLI (it will idle until something comes in)
dotnet run --project samples/ExpenseFlow/Cli -- --role manager

# 3. In a THIRD terminal: run the audit CLI (tails every workflow event via Postgres LISTEN/NOTIFY)
dotnet run --project samples/ExpenseFlow/Cli -- --role audit

# 4. In a FOURTH terminal: submit an expense above the $500 threshold so manager review fires
dotnet run --project samples/ExpenseFlow/Cli -- --role employee \
  --employee alice --amount 1247.00 --description "PDC travel"
```

The employee CLI will block waiting for the outcome. Approve or reject in the manager terminal,
and the employee will print the result and exit. The audit terminal shows the whole lifecycle
of events flowing through in real time.

## Things to try

| Demo | What to do |
|---|---|
| **Auto-approve** | Submit under $500 — no manager review, instance completes in milliseconds. |
| **Manager approve** | Submit over $500, approve in manager — outcome is `approved`. |
| **Manager reject** | Submit over $500, reject in manager (add a comment) — outcome is `rejected`, comment is included. |
| **Timeout escalation** | Submit over $500, **wait 60 seconds** without responding in manager — `EscalateToVp` fires, outcome is `escalated`. |
| **Process restart mid-flight** | Submit over $500, then `docker compose restart host`. Approve in manager *after* the host is back. The host loads the snapshot, resumes the instance, and the workflow completes normally — the queued Kafka message is delivered after restart. |
| **Multiple submissions** | Run several `--role employee` invocations in parallel; one manager queues them up. |
| **Inspect durable state** | Open [Adminer](http://localhost:8081) (server `postgres`, user/pass/db `marcato`) and browse `workflow_events` and `workflow_snapshots` — watch the log and snapshots fill in as a flow runs. |

> **Run a single manager.** The review topic is auto-created with one partition, so only one
> `--role manager` terminal is ever assigned it; extra manager terminals join the group but stand by
> idle (they take over only if the active one exits). Approving a review for a workflow that has
> already finished (e.g. it timed out and escalated while you deliberated) is a safe no-op — the host
> logs `Resume no-op … no waiting instance` and the decision is ignored.

## Configuration knobs

| Env var | Default | Purpose |
|---|---|---|
| `EXPENSEFLOW_MANAGER_TIMEOUT_SECONDS` | `60` | Set higher for "real" 48-hour timeout, lower (5–10) for faster timeout demos. Resolved once at host startup. |
| `ConnectionStrings__Postgres` | compose-internal | Override if pointing at an external Postgres. |
| `Kafka__BootstrapServers` | `kafka:9092` (compose-internal) | Override for an external Kafka. |
| `KAFKA_BOOTSTRAP_SERVERS` | `localhost:29092` (CLI default) | CLI talks to compose's external listener; override if compose isn't running. |
| `POSTGRES_CONNECTION_STRING` | `localhost / marcato / marcato` (CLI default) | Audit CLI's Postgres connection. |

## What this demonstrates about Marcato

1. **Durable persistence + index rehydration.** Every lifecycle event lands in Postgres (`workflow_events`) and snapshots in `workflow_snapshots` — and a parked snapshot records its open waits (correlation values + the anchored timeout deadline). The correlation and deadline indexes are in-memory here, so they're empty on a fresh process; at startup the host's rehydrator reprojects them from the waiting snapshots (`re-armed N correlation(s) and N deadline(s)` in the log) **before** the Kafka bridge and deadline poller start. Kill the host mid-flight, restart, and a reply that arrives afterward still resumes the right instance — and the timeout still fires — because the indexes were rebuilt from durable state, not lost with the process.
2. **Message-wait suspension.** When the workflow parks on `ReceiveOrTimeout`, the in-memory instance is snapshotted and forgotten. The `KafkaInboxBridge` reconstitutes it from the snapshot when the matching message arrives.
3. **Timeout race.** The same suspension carries a deadline; the `DeadlinePoller` fires `engine.ExpireWait` when it elapses, taking the timeout branch of the workflow.
4. **Audit feed without Kafka.** The `--role audit` CLI doesn't touch Kafka — it subscribes to the Postgres event stream via `LISTEN`/`NOTIFY`. The audit story is "just another database client," no separate streaming infrastructure.
5. **Topic-level decoupling.** The workflow's `MessageActivity` listens on a `messageType` string (`manager-decision`), not on a Kafka topic — the wire mapping is a host-side configuration concern, not part of the workflow definition.
