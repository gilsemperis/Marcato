using System;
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
