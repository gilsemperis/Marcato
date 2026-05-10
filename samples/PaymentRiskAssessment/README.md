# Payment Risk Assessment — VibeWorkflow Sample

A payment authorization workflow that combines parallel multi-source risk scoring,
conditional routing, an MFA retry loop, and parallel post-transaction housekeeping
— all expressed as a single, readable workflow definition with no explicit state
variables.

## Workflow Diagram

```mermaid
flowchart TD
    Start([Start]) --> Fork1

    Fork1{AND-split}
    Fork1 -->|branch| FraudAPI["🔍 Fraud Detection API\nfraudScore, fraudFlags"]
    Fork1 -->|branch| BehavAPI["📊 Behavioral Analytics API\nanomalyScore, anomalyFlags"]
    Fork1 -->|branch| DevAPI["📱 Device Fingerprint API\ndeviceTrust, deviceRiskScore"]
    Fork1 -->|branch| GeoAPI["🌍 Geolocation API\nlocationRisk, velocityFlag"]

    FraudAPI --> Join1{AND-join}
    BehavAPI --> Join1
    DevAPI   --> Join1
    GeoAPI   --> Join1

    Join1 --> Aggregate["⚖️ Aggregate Risk Score\nfraud×0.4 + behavioral×0.3\n+ device×0.2 + location×0.1\n→ compositeRiskScore, riskLevel"]

    Aggregate --> Route{XOR-split\nrisk-routing}

    Route -->|riskLevel == High| InitMFA["📲 Initiate MFA Challenge\nSMS / push / TOTP"]

    InitMFA --> LoopCond{"Repeat\nmfaStatus == Pending\nAND attempts < 3"}

    LoopCond -->|condition true| Poll["🔄 Poll MFA Response\n+1 attempt"]
    Poll --> LoopCond

    LoopCond -->|condition false| MFADec{XOR-split\nmfa-outcome}

    MFADec -->|mfaStatus == Approved| ExecH["💳 Execute Transaction\n(step-up verified)"]
    MFADec -->|else| Decline["🚫 Decline Transaction\ntimeout or denied"]

    Route -->|riskLevel == Medium| ExecM["💳 Execute Transaction"]
    ExecM --> Review["📋 Queue Async\nFraud Review"]

    Route -->|else - Low| ExecL["💳 Execute Transaction\n(fast path)"]

    ExecH  --> JoinRoute{XOR-join}
    Decline --> JoinRoute
    Review --> JoinRoute
    ExecL  --> JoinRoute

    JoinRoute --> Fork2{AND-split}

    Fork2 -->|branch| RiskModel["🤖 Update Risk Model\nfeed outcome back to ML"]
    Fork2 -->|branch| Notify["🔔 Send User Notification\napproved / declined"]

    RiskModel --> Join2{AND-join}
    Notify    --> Join2

    Join2 --> End([End])

    style Fork1     fill:#dbeafe,stroke:#3b82f6
    style Join1     fill:#dbeafe,stroke:#3b82f6
    style Fork2     fill:#dbeafe,stroke:#3b82f6
    style Join2     fill:#dbeafe,stroke:#3b82f6
    style Route     fill:#fef3c7,stroke:#f59e0b
    style MFADec    fill:#fef3c7,stroke:#f59e0b
    style JoinRoute fill:#fef3c7,stroke:#f59e0b
    style LoopCond  fill:#ede9fe,stroke:#7c3aed
    style Decline   fill:#fee2e2,stroke:#ef4444
    style ExecH     fill:#dcfce7,stroke:#16a34a
    style ExecM     fill:#dcfce7,stroke:#16a34a
    style ExecL     fill:#dcfce7,stroke:#16a34a
```

## What This Demonstrates

| Pattern | Where used |
| --- | --- |
| AND-split / fork | 4-way parallel risk check fan-out |
| AND-join | Wait for all 4 risk signals before aggregating |
| Weighted aggregation | `AggregateRiskScoreActivity` — pure business logic, no routing code |
| XOR-split / decision | 3-branch routing (High / Medium / Low) |
| While loop (Repeat) | MFA polling — up to 3 attempts, exits on response or exhaustion |
| Nested XOR-split | Approve vs. decline based on MFA outcome |
| XOR-join | All three routing branches converge to a single exit |
| AND-split / fork | Parallel post-transaction: risk model update + user notification |

## Scenarios

| # | Transaction | Risk level | MFA | Result |
| --- | --- | --- | --- | --- |
| 1 | $45 · Acme Coffee · trusted device | Low (9/100) | not triggered | Approved (fast path) |
| 2 | $750 · TechGadgets · unknown device | Medium (50/100) | not triggered | Approved + async review queued |
| 3 | $8,500 · FXTrader · suspicious device + velocity flag | High (78/100) | approved on poll 2 | Approved (step-up verified) |
| 4 | $12,000 · LuxuryGoods · suspicious device + velocity flag | High (78/100) | no response (3 polls) | Declined (timeout) |

## Running the Sample

```bash
dotnet run --project samples/PaymentRiskAssessment
```

## State Machine Comparison

Implementing this as a classic state machine requires tracking every combination
of concurrent state explicitly:

- **4-way parallel join** — 2⁴ = 16 intermediate states ("which of the four
  risk services have responded so far"). Adding a 5th check doubles this to 32.
- **MFA retry loop** — 3 attempts × 3 possible outcomes = 9 loop states, each
  needing transitions into the approve/decline decision.
- **Final parallel fork** — 4 additional composite states.

**State machine total: ~50 states, ~90 explicit transitions** before any
business logic is encoded.

**VibeWorkflow definition ([PaymentRiskWorkflow.cs](PaymentRiskWorkflow.cs)):
68 lines, 0 explicit intermediate states, 0 "which services responded"
tracking variables.**

The Petri net engine handles all synchronization semantics automatically.
Every new risk signal added to the fork costs one `Branch(...)` call —
not an exponential growth in state count.
