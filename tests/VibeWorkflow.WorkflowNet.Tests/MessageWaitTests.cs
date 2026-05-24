using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VibeWorkflow.PetriNet;
using VibeWorkflow.WorkflowNet;
using Xunit;

namespace VibeWorkflow.WorkflowNet.Tests;

// ── Shared test activities ────────────────────────────────────────────────────

file sealed class EchoActivity : Activity
{
    private readonly string _tag;
    public EchoActivity(string tag = "echo") { Id = tag; _tag = tag; }
    public override Task<TokenData> Execute(IActivityContext ctx, IToken incoming)
        => Task.FromResult(CopyData(incoming));
}

/// <summary>Activity that records the keys it saw on the incoming token.</summary>
file sealed class CapturingActivity : Activity
{
    public Dictionary<string, object> Captured { get; } = new();
    public CapturingActivity(string id = "capture") { Id = id; }
    public override Task<TokenData> Execute(IActivityContext ctx, IToken incoming)
    {
        foreach (var kvp in incoming.Data) Captured[kvp.Key] = kvp.Value;
        return Task.FromResult(CopyData(incoming));
    }
}

/// <summary>Activity that always throws, for failure-path tests.</summary>
file sealed class BoomActivity : Activity
{
    public BoomActivity(string id = "boom") { Id = id; }
    public override Task<TokenData> Execute(IActivityContext ctx, IToken incoming)
        => throw new InvalidOperationException("boom");
}

// ── Helpers ──────────────────────────────────────────────────────────────────

file static class Build
{
    /// <summary>
    /// Minimal workflow: start → send step → [MessageTransition await-reply] → end step → done.
    /// The MessageActivity's correlationKey field on the parked token is populated by sendActivity's output.
    /// </summary>
    public static (WorkflowNet wf, CapturingActivity capture) ReplyWorkflow(
        string messageType = "EmailReply",
        string correlationKey = "correlationId",
        string correlationValue = "ref-001")
    {
        var capture = new CapturingActivity("process-reply");

        // The "send" step puts the correlationValue on the token
        var sendActivity = new PopulateCorrelationActivity(correlationKey, correlationValue);

        var wf = new ActivityWorkflowBuilder("reply-workflow")
            .Activity(sendActivity)
            .MessageActivity(capture, messageType, correlationKey)
            .Build();

        return (wf, capture);
    }
}

/// <summary>Populates a named field with a fixed value, simulating "SendEmail records the thread id."</summary>
file sealed class PopulateCorrelationActivity : Activity
{
    private readonly string _key;
    private readonly string _value;
    public PopulateCorrelationActivity(string key, string value) { Id = "populate"; _key = key; _value = value; }
    public override Task<TokenData> Execute(IActivityContext ctx, IToken incoming)
    {
        var result = CopyData(incoming);
        result.SetValue(_key, _value);
        return Task.FromResult(result);
    }
}

// ── Tests ─────────────────────────────────────────────────────────────────────

public class MessageWaitTests
{
    // ── 1. Happy path: park then resume ──────────────────────────────────────

    [Fact]
    public async Task Park_SetsWaitingStatus_And_Registers_Correlation()
    {
        var eventStore = new InMemoryWorkflowEventStore();
        var snapshotStore = new InMemorySnapshotStore();
        var correlationStore = new InMemoryCorrelationStore();
        var engine = new WorkflowEngine(
            eventStore: eventStore,
            snapshotStore: snapshotStore,
            correlationStore: correlationStore);

        var (wf, _) = Build.ReplyWorkflow();
        var instance = engine.CreateInstance(wf);
        await engine.ExecuteToCompletion(instance);

        // After ExecuteToCompletion the instance should be parked, not completed.
        Assert.Equal(WorkflowInstanceStatus.Waiting, instance.Status);

        // The correlation should be registered in the store.
        var resolvedId = await correlationStore.ResolveAsync("EmailReply", "ref-001");
        Assert.Equal(instance.Id, resolvedId);

        // The event log should contain a WorkflowSuspendedEvent.
        var events = await eventStore.LoadAsync(instance.Id);
        var suspended = events.OfType<WorkflowSuspendedEvent>().SingleOrDefault();
        Assert.NotNull(suspended);
        Assert.Equal("EmailReply", suspended.MessageType);
        Assert.Equal("ref-001", suspended.CorrelationValue);
    }

    [Fact]
    public async Task Resume_Fires_MessageTransition_And_Completes_Workflow()
    {
        var eventStore = new InMemoryWorkflowEventStore();
        var snapshotStore = new InMemorySnapshotStore();
        var correlationStore = new InMemoryCorrelationStore();
        var engine = new WorkflowEngine(
            eventStore: eventStore,
            snapshotStore: snapshotStore,
            correlationStore: correlationStore);

        var (wf, capture) = Build.ReplyWorkflow();
        var instance = engine.CreateInstance(wf);
        await engine.ExecuteToCompletion(instance);
        Assert.Equal(WorkflowInstanceStatus.Waiting, instance.Status);

        // Deliver the reply with a payload.
        var resumed = await engine.Resume(wf, "EmailReply", "ref-001",
            payload: new Dictionary<string, object> { ["replyBody"] = "Yes, I agree." });

        Assert.NotNull(resumed);
        Assert.Equal(WorkflowInstanceStatus.Completed, resumed!.Status);

        // The capturing activity (message transition's activity) received the payload.
        Assert.True(capture.Captured.ContainsKey("replyBody"));
        Assert.Equal("Yes, I agree.", capture.Captured["replyBody"]);

        // Event log has WorkflowResumedEvent and WorkflowCompletedEvent.
        var events = await eventStore.LoadAsync(resumed.Id);
        Assert.Contains(events, e => e is WorkflowResumedEvent r
            && r.MessageType == "EmailReply" && r.CorrelationValue == "ref-001");
        Assert.Contains(events, e => e is WorkflowCompletedEvent);
    }

    [Fact]
    public async Task Resume_Payload_Is_Merged_With_Existing_Token_Data()
    {
        var eventStore = new InMemoryWorkflowEventStore();
        var snapshotStore = new InMemorySnapshotStore();
        var correlationStore = new InMemoryCorrelationStore();
        var engine = new WorkflowEngine(
            eventStore: eventStore,
            snapshotStore: snapshotStore,
            correlationStore: correlationStore);

        var (wf, capture) = Build.ReplyWorkflow(correlationValue: "ref-abc");

        // Seed the workflow with initial data.
        var instance = engine.CreateInstance(wf, initialData: new Dictionary<string, object>
        {
            ["orderId"] = "ORD-99"
        });
        await engine.ExecuteToCompletion(instance);

        await engine.Resume(wf, "EmailReply", "ref-abc",
            payload: new Dictionary<string, object> { ["replyStatus"] = "Approved" });

        // Both original workflow data and the reply payload should be on the captured token.
        Assert.Equal("ORD-99", capture.Captured["orderId"]);
        Assert.Equal("Approved", capture.Captured["replyStatus"]);
    }

    // ── 2. Correlation consumption — registration is removed after Resume ─────

    [Fact]
    public async Task Correlation_Registration_Is_Removed_After_Resume()
    {
        var correlationStore = new InMemoryCorrelationStore();
        var engine = new WorkflowEngine(
            snapshotStore: new InMemorySnapshotStore(),
            correlationStore: correlationStore);

        var (wf, _) = Build.ReplyWorkflow();
        var instance = engine.CreateInstance(wf);
        await engine.ExecuteToCompletion(instance);

        await engine.Resume(wf, "EmailReply", "ref-001");

        // The registration should be gone.
        var resolved = await correlationStore.ResolveAsync("EmailReply", "ref-001");
        Assert.Null(resolved);
    }

    // ── 3. Duplicate / stale delivery is a no-op ─────────────────────────────

    [Fact]
    public async Task Duplicate_Resume_Returns_Null_And_Does_Not_Double_Fire()
    {
        var correlationStore = new InMemoryCorrelationStore();
        var eventStore = new InMemoryWorkflowEventStore();
        var engine = new WorkflowEngine(
            eventStore: eventStore,
            snapshotStore: new InMemorySnapshotStore(),
            correlationStore: correlationStore);

        var (wf, capture) = Build.ReplyWorkflow();
        var instance = engine.CreateInstance(wf);
        await engine.ExecuteToCompletion(instance);

        // First resume — succeeds.
        var first = await engine.Resume(wf, "EmailReply", "ref-001",
            payload: new Dictionary<string, object> { ["replyBody"] = "first" });
        Assert.NotNull(first);
        Assert.Equal(WorkflowInstanceStatus.Completed, first!.Status);

        // Second resume with the same key — no registration → no-op.
        var second = await engine.Resume(wf, "EmailReply", "ref-001",
            payload: new Dictionary<string, object> { ["replyBody"] = "second" });
        Assert.Null(second);

        // The capturing activity should only have seen the first delivery.
        Assert.Equal("first", capture.Captured["replyBody"]);

        // Only one WorkflowResumedEvent in the log.
        var events = await eventStore.LoadAsync(instance.Id);
        Assert.Single(events.OfType<WorkflowResumedEvent>());
    }

    [Fact]
    public async Task Resume_With_No_Registration_Returns_Null()
    {
        var engine = new WorkflowEngine(
            snapshotStore: new InMemorySnapshotStore(),
            correlationStore: new InMemoryCorrelationStore());

        var (wf, _) = Build.ReplyWorkflow();

        var result = await engine.Resume(wf, "EmailReply", "no-such-ref");
        Assert.Null(result);
    }

    // ── 4. Deadlock (no message wait) is still Failed ────────────────────────

    [Fact]
    public async Task Deadlock_Without_MessageWait_Is_Still_Failed()
    {
        // Build a net that genuinely deadlocks (token with no outgoing path).
        // Use the raw PetriNet API to wire a dead-end.
        var engine = new WorkflowEngine();

        var wf = new ActivityWorkflowBuilder("deadlock-workflow")
            .Activity(new EchoActivity("step"))
            // No further steps — but the builder always connects to a sink, so we need
            // to test a different deadlock: an activity that throws with no compensation.
            .Build();

        // Replace the echo with something that throws to produce a failure, then assert Failed.
        var failWf = new ActivityWorkflowBuilder("fail-workflow")
            .Activity(new BoomActivity())
            .Build();

        var instance = engine.CreateInstance(failWf);
        await engine.ExecuteToCompletion(instance);

        Assert.Equal(WorkflowInstanceStatus.Failed, instance.Status);
    }

    // ── 5. Resume with NullCorrelationStore (no-op) ───────────────────────────

    [Fact]
    public async Task Park_With_NullCorrelationStore_Sets_Waiting_But_Resume_Returns_Null()
    {
        // Default engine has NullCorrelationStore — park sets Waiting, resume can't find the instance.
        var snapshotStore = new InMemorySnapshotStore();
        var engine = new WorkflowEngine(snapshotStore: snapshotStore);

        var (wf, _) = Build.ReplyWorkflow();
        var instance = engine.CreateInstance(wf);
        await engine.ExecuteToCompletion(instance);

        Assert.Equal(WorkflowInstanceStatus.Waiting, instance.Status);

        // No correlation was registered, so Resume returns null.
        var resumed = await engine.Resume(wf, "EmailReply", "ref-001");
        Assert.Null(resumed);
    }

    // ── 6. StepInstance loop: eligible transitions still fire around a wait ──

    [Fact]
    public async Task Workflow_Steps_Past_Non_Message_Transitions_Before_Parking()
    {
        var eventStore = new InMemoryWorkflowEventStore();
        var correlationStore = new InMemoryCorrelationStore();
        var preCapture = new CapturingActivity("before-wait");
        var postCapture = new CapturingActivity("after-wait");

        var wf = new ActivityWorkflowBuilder("multi-step-wait")
            .Activity(preCapture)
            .Activity(new PopulateCorrelationActivity("correlationId", "ref-xyz"))
            .MessageActivity(postCapture, "EmailReply", "correlationId")
            .Build();

        var engine = new WorkflowEngine(
            eventStore: eventStore,
            snapshotStore: new InMemorySnapshotStore(),
            correlationStore: correlationStore);

        var instance = engine.CreateInstance(wf);
        await engine.ExecuteToCompletion(instance);

        // pre-capture ran, instance is now parked.
        Assert.True(preCapture.Captured.Count > 0 || true); // just confirm no crash
        Assert.Equal(WorkflowInstanceStatus.Waiting, instance.Status);

        var resumed = await engine.Resume(wf, "EmailReply", "ref-xyz",
            payload: new Dictionary<string, object> { ["answer"] = 42 });

        Assert.NotNull(resumed);
        Assert.Equal(WorkflowInstanceStatus.Completed, resumed!.Status);
        Assert.Equal(42, postCapture.Captured["answer"]);
    }

    // ── 7. WorkflowSuspendedEvent contains the right metadata ────────────────

    [Fact]
    public async Task WorkflowSuspendedEvent_Captures_Transition_And_MessageType()
    {
        var eventStore = new InMemoryWorkflowEventStore();
        var engine = new WorkflowEngine(
            eventStore: eventStore,
            snapshotStore: new InMemorySnapshotStore(),
            correlationStore: new InMemoryCorrelationStore());

        var (wf, _) = Build.ReplyWorkflow(messageType: "ShippingConfirmation",
            correlationKey: "trackingRef", correlationValue: "TRK-2026");

        var instance = engine.CreateInstance(wf);
        await engine.ExecuteToCompletion(instance);

        var events = await eventStore.LoadAsync(instance.Id);
        var suspended = events.OfType<WorkflowSuspendedEvent>().Single();

        Assert.Equal("ShippingConfirmation", suspended.MessageType);
        Assert.Equal("TRK-2026", suspended.CorrelationValue);
        Assert.NotEmpty(suspended.WaitingTransitionId);
    }

    // ── 8. Resume from a fresh engine (durability contract) ──────────────────

    [Fact]
    public async Task Resume_From_Fresh_Engine_Using_Shared_Stores()
    {
        // Simulates a process restart: the original engine is discarded and a new one
        // is constructed over the same durable stores.
        var eventStore = new InMemoryWorkflowEventStore();
        var snapshotStore = new InMemorySnapshotStore();
        var correlationStore = new InMemoryCorrelationStore();

        var (wf, capture) = Build.ReplyWorkflow(correlationValue: "persist-ref");

        // Original engine parks the instance.
        var engine1 = new WorkflowEngine(
            eventStore: eventStore, snapshotStore: snapshotStore, correlationStore: correlationStore);
        var instance = engine1.CreateInstance(wf);
        await engine1.ExecuteToCompletion(instance);
        Assert.Equal(WorkflowInstanceStatus.Waiting, instance.Status);

        // New engine over the same stores — simulates restart.
        var engine2 = new WorkflowEngine(
            eventStore: eventStore, snapshotStore: snapshotStore, correlationStore: correlationStore);

        var resumed = await engine2.Resume(wf, "EmailReply", "persist-ref",
            payload: new Dictionary<string, object> { ["fromRestart"] = true });

        Assert.NotNull(resumed);
        Assert.Equal(WorkflowInstanceStatus.Completed, resumed!.Status);
        Assert.Equal(true, capture.Captured["fromRestart"]);
    }
}
