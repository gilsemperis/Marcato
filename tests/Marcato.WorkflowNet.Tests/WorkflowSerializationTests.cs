using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Marcato.PetriNet;
using Marcato.WorkflowNet.Serialization;
using Xunit;

namespace Marcato.WorkflowNet.Tests;

/// <summary>
/// Round-trip tests for the YAML loader slice (activity + decision): a definition loads to a
/// runnable net, config flows through the context, decision guards route correctly, and transition
/// ids are deterministic across reloads so they stay valid for the event store.
/// </summary>
public class WorkflowSerializationTests
{
    // Guard uses a single-quoted YAML scalar so the double-quoted indexer key survives:
    //   when: '(bool)data["isValid"]'
    private const string ValidationFlowYaml = @"
name: validation-flow
version: 1
steps:
  - activity: SetValidity
    name: set-validity
    with:
      valid: true
  - decision: validation-result
    branches:
      - when: '(bool)data[""isValid""]'
        do:
          - activity: Approve
            name: approve
    else:
      do:
        - activity: Reject
          name: reject
";

    private static WorkflowDefinitionLoader CreateLoader() => new(
        new ActivityRegistry()
            .Register<SetValidityActivity>("SetValidity")
            .Register<ApproveActivity>("Approve")
            .Register<RejectActivity>("Reject"));

    [Fact]
    public async Task Loaded_Workflow_RoutesThroughThenBranch_WhenConfigDrivesGuardTrue()
    {
        var net = CreateLoader().Load(ValidationFlowYaml);

        var store = new InMemoryWorkflowEventLog();
        var engine = new WorkflowEngine(eventLog: store);
        var instance = engine.CreateInstance(net, "vf-001");
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var transitions = (await store.ReadInstanceAsync("vf-001")).OfType<TransitionCompletedEvent>().ToList();
        transitions.Should().Contain(e => e.ActivityId == "approve");
        transitions.Should().NotContain(e => e.ActivityId == "reject");
    }

    [Fact]
    public async Task Loaded_Workflow_RoutesThroughElseBranch_WhenConfigDrivesGuardFalse()
    {
        var yaml = ValidationFlowYaml.Replace("valid: true", "valid: false");
        var net = CreateLoader().Load(yaml);

        var store = new InMemoryWorkflowEventLog();
        var engine = new WorkflowEngine(eventLog: store);
        var completed = await engine.ExecuteToCompletion(engine.CreateInstance(net, "vf-002"));

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var transitions = (await store.ReadInstanceAsync("vf-002")).OfType<TransitionCompletedEvent>().ToList();
        transitions.Should().Contain(e => e.ActivityId == "reject");
        transitions.Should().NotContain(e => e.ActivityId == "approve");
    }

    [Fact]
    public void TransitionIds_AreDeterministic_AcrossReloads()
    {
        var loader = CreateLoader();

        var first = loader.Load(ValidationFlowYaml).Transitions.Select(t => t.Id).OrderBy(x => x).ToList();
        var second = loader.Load(ValidationFlowYaml).Transitions.Select(t => t.Id).OrderBy(x => x).ToList();

        second.Should().Equal(first);
        // Step names appear verbatim as transition ids — no random GUID suffix.
        first.Should().Contain(new[] { "set-validity", "approve", "reject" });
    }

    [Fact]
    public void UnregisteredActivity_Throws_WithActionableMessage()
    {
        var yaml = @"
name: bad-flow
steps:
  - activity: NotRegistered
    name: x
";
        var act = () => CreateLoader().Load(yaml);
        act.Should().Throw<WorkflowDefinitionException>()
            .WithMessage("*NotRegistered*not registered*");
    }

    [Fact]
    public void DuplicateStepName_Throws()
    {
        var yaml = @"
name: dup-flow
steps:
  - activity: Approve
    name: same
  - activity: Reject
    name: same
";
        var act = () => CreateLoader().Load(yaml);
        act.Should().Throw<WorkflowDefinitionException>().WithMessage("*Duplicate name 'same'*");
    }

    // --- repeat ------------------------------------------------------------------------------

    private const string RetryFlowYaml = @"
name: retry-flow
steps:
  - activity: InitCount
    name: init-count
  - repeat: try-loop
    while: '(int)data[""count""] < 3'
    do:
      - activity: Increment
        name: increment
  - activity: Finish
    name: finish
";

    private static WorkflowDefinitionLoader RepeatLoader() => new(
        new ActivityRegistry()
            .Register<InitCountActivity>("InitCount")
            .Register<IncrementActivity>("Increment")
            .Register<NoOpActivity>("Finish"));

    [Fact]
    public async Task Repeat_RunsBody_UntilGuardFalse()
    {
        var net = RepeatLoader().Load(RetryFlowYaml);

        var store = new InMemoryWorkflowEventLog();
        var engine = new WorkflowEngine(eventLog: store);
        var completed = await engine.ExecuteToCompletion(engine.CreateInstance(net, "rf-001"));

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        // Guard count<3 over count starting at 0 → body fires exactly 3 times, then 'finish' runs.
        var events = (await store.ReadInstanceAsync("rf-001")).OfType<TransitionCompletedEvent>().ToList();
        events.Count(e => e.ActivityId == "increment").Should().Be(3);
        events.Should().ContainSingle(e => e.ActivityId == "finish");
    }

    [Fact]
    public void Repeat_TransitionIds_AreDeterministic_AndDerivedFromRepeatId()
    {
        var loader = RepeatLoader();
        var first = loader.Load(RetryFlowYaml).Transitions.Select(t => t.Id).OrderBy(x => x).ToList();
        var second = loader.Load(RetryFlowYaml).Transitions.Select(t => t.Id).OrderBy(x => x).ToList();

        second.Should().Equal(first);
        first.Should().Contain(new[] { "try-loop_init", "try-loop_condition", "try-loop_loopback", "increment" });
    }

    [Fact]
    public void Repeat_WithoutBody_Throws()
    {
        var yaml = @"
name: bad
steps:
  - repeat: loop
    while: '(int)data[""n""] < 1'
";
        var act = () => RepeatLoader().Load(yaml);
        act.Should().Throw<WorkflowDefinitionException>().WithMessage("*non-empty 'do' body*");
    }

    // --- activity kinds ----------------------------------------------------------------------

    [Fact]
    public void ManualKind_BuildsManualTransition_WithRole()
    {
        var net = KindLoader().Load(@"
name: review-flow
steps:
  - activity: Step
    name: review
    kind: manual
    role: approver
");
        var t = net.Transitions.OfType<ManualTransition>().Single(x => x.Id == "review");
        t.RequiredRole.Should().Be("approver");
    }

    [Fact]
    public void MessageKind_BuildsMessageTransition_WithTypeAndKey()
    {
        var net = KindLoader().Load(@"
name: await-flow
steps:
  - activity: Step
    name: await-approval
    kind: message
    messageType: approval
    correlationKey: requestId
");
        var t = net.Transitions.OfType<MessageTransition>().Single(x => x.Id == "await-approval");
        t.MessageType.Should().Be("approval");
        t.CorrelationKey.Should().Be("requestId");
    }

    [Fact]
    public void TimedKind_BuildsTimedTransition_WithParsedDelay()
    {
        var net = KindLoader().Load(@"
name: remind-flow
steps:
  - activity: Step
    name: send-reminder
    kind: timed
    delay: 15m
");
        var t = net.Transitions.OfType<TimedTransition>().Single(x => x.Id == "send-reminder");
        t.Delay.Should().Be(TimeSpan.FromMinutes(15));
    }

    [Fact]
    public void MessageKind_MissingCorrelationKey_Throws()
    {
        var act = () => KindLoader().Load(@"
name: bad
steps:
  - activity: Step
    name: await
    kind: message
    messageType: approval
");
        act.Should().Throw<WorkflowDefinitionException>().WithMessage("*correlationKey*");
    }

    [Fact]
    public void TimedKind_BadDurationUnit_Throws()
    {
        var act = () => KindLoader().Load(@"
name: bad
steps:
  - activity: Step
    name: wait
    kind: timed
    delay: 15x
");
        act.Should().Throw<WorkflowDefinitionException>().WithMessage("*unit*");
    }

    private static WorkflowDefinitionLoader KindLoader() =>
        new(new ActivityRegistry().Register<NoOpActivity>("Step"));

    // --- fork --------------------------------------------------------------------------------

    [Fact]
    public async Task Fork_RunsAllBranches()
    {
        var net = new WorkflowDefinitionLoader(new ActivityRegistry()
            .Register<NoOpActivity>("Left").Register<NoOpActivity>("Right").Register<NoOpActivity>("Finish"))
            .Load(@"
name: parallel-flow
steps:
  - fork: checks
    branches:
      - do:
          - activity: Left
            name: left
      - do:
          - activity: Right
            name: right
  - activity: Finish
    name: finish
");
        var store = new InMemoryWorkflowEventLog();
        var engine = new WorkflowEngine(eventLog: store);
        var completed = await engine.ExecuteToCompletion(engine.CreateInstance(net, "pf-001"));

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        var done = (await store.ReadInstanceAsync("pf-001")).OfType<TransitionCompletedEvent>()
            .Select(e => e.ActivityId).ToList();
        done.Should().Contain(new[] { "left", "right", "finish" });
    }

    // --- receive (message-or-timeout) --------------------------------------------------------

    private const string ApprovalFlowYaml = @"
name: approval-flow
steps:
  - activity: SetReq
    name: set-req
  - receive: await
    messageType: approval
    correlationKey: requestId
    timeout: 60s
    onReply:
      do:
        - activity: Approve
          name: approved
    onTimeout:
      do:
        - activity: Escalate
          name: escalated
";

    private static WorkflowDefinitionLoader ApprovalLoader() => new(new ActivityRegistry()
        .Register<SetReqActivity>("SetReq")
        .Register<NoOpActivity>("Approve").Register<NoOpActivity>("Escalate"));

    [Fact]
    public void Receive_BuildsMessageAndTimedTransitions_WithStableIds()
    {
        var net = ApprovalLoader().Load(ApprovalFlowYaml);

        var msg = net.Transitions.OfType<MessageTransition>().Single(t => t.Id == "await_receive");
        msg.MessageType.Should().Be("approval");
        msg.CorrelationKey.Should().Be("requestId");
        net.Transitions.OfType<TimedTransition>().Single(t => t.Id == "await_timeout")
            .Delay.Should().Be(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task Receive_TakesReplyBranch_OnResume()
    {
        var net = ApprovalLoader().Load(ApprovalFlowYaml);
        var store = new InMemoryWorkflowEventLog();
        var engine = new WorkflowEngine(
            eventLog: store,
            snapshotStore: new InMemorySnapshotStore(),
            correlationStore: new InMemoryCorrelationStore());

        var instance = engine.CreateInstance(net, "ap-001");   // set-req stamps requestId=R1
        await engine.ExecuteToCompletion(instance);
        instance.Status.Should().Be(WorkflowInstanceStatus.Waiting);

        var resumed = await engine.Resume(net, "approval", "R1");
        resumed!.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var done = (await store.ReadInstanceAsync("ap-001")).OfType<TransitionCompletedEvent>()
            .Select(e => e.ActivityId).ToList();
        done.Should().Contain("approved");
        done.Should().NotContain("escalated");
    }

    // --- recover -----------------------------------------------------------------------------

    [Fact]
    public void Recover_BuildsRecoveryScope_WithStableIds()
    {
        var net = new WorkflowDefinitionLoader(new ActivityRegistry().Register<NoOpActivity>("Charge"))
            .Load(@"
name: recover-flow
steps:
  - recover: charge-scope
    maxRetries: 2
    do:
      - activity: Charge
        name: charge
");
        net.Transitions.Select(t => t.Id).Should()
            .Contain(new[] { "charge-scope_rp_enter", "charge-scope_rp_exit", "charge" });
    }

    // --- sub-workflow ------------------------------------------------------------------------

    [Fact]
    public async Task SubWorkflow_RunsChildOnSameEngine_AndContinues()
    {
        var child = new WorkflowDefinitionLoader(new ActivityRegistry().Register<NoOpActivity>("ChildStep"))
            .Load(@"
name: child-wf
steps:
  - activity: ChildStep
    name: child-step
");
        var childRegistry = new InMemoryWorkflowRegistry().Register(child);

        var store = new InMemoryWorkflowEventLog();
        var engine = new WorkflowEngine(eventLog: store);

        var parent = new WorkflowDefinitionLoader(
            new ActivityRegistry().Register<NoOpActivity>("AfterChild"),
            engine: engine, childWorkflows: childRegistry)
            .Load(@"
name: parent-wf
steps:
  - subWorkflow: child-wf
    name: call-child
  - activity: AfterChild
    name: after-child
");

        var completed = await engine.ExecuteToCompletion(engine.CreateInstance(parent, "pw-001"));
        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        // The sub-workflow transition completing proves the child ran to completion inside the
        // parent (a child failure would fail the step); after-child proves flow continued past it.
        // Assert on the stable TransitionId ("call-child" = the step name); the activity id is the
        // child workflow's name ("child-wf").
        var done = (await store.ReadInstanceAsync("pw-001")).OfType<TransitionCompletedEvent>()
            .Select(e => e.TransitionId).ToList();
        done.Should().Contain(new[] { "call-child", "after-child" });
    }

    [Fact]
    public void SubWorkflow_WithoutEngineOrRegistry_Throws()
    {
        var act = () => new WorkflowDefinitionLoader(new ActivityRegistry()).Load(@"
name: bad
steps:
  - subWorkflow: child-wf
    name: call-child
");
        act.Should().Throw<WorkflowDefinitionException>().WithMessage("*engine*");
    }

    // --- test activities ---------------------------------------------------------------------

    public sealed class SetValidityActivity : Activity
    {
        public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
        {
            var result = CopyData(incomingToken);
            var valid = context.Config.TryGetValue("valid", out var v) && Convert.ToBoolean(v);
            result.SetValue("isValid", valid);
            return Task.FromResult(result);
        }
    }

    public sealed class ApproveActivity : Activity
    {
        public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
            => Task.FromResult(CopyData(incomingToken));
    }

    public sealed class RejectActivity : Activity
    {
        public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
            => Task.FromResult(CopyData(incomingToken));
    }

    public sealed class NoOpActivity : Activity
    {
        public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
            => Task.FromResult(CopyData(incomingToken));
    }

    public sealed class SetReqActivity : Activity
    {
        public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
        {
            var result = CopyData(incomingToken);
            result.SetValue("requestId", "R1");
            return Task.FromResult(result);
        }
    }

    public sealed class InitCountActivity : Activity
    {
        public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
        {
            var result = CopyData(incomingToken);
            result.SetValue("count", 0);
            return Task.FromResult(result);
        }
    }

    public sealed class IncrementActivity : Activity
    {
        public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
        {
            var result = CopyData(incomingToken);
            result.SetValue("count", (int)incomingToken.Data["count"] + 1);
            return Task.FromResult(result);
        }
    }
}
