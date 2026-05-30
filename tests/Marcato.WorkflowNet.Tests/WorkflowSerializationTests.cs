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
}
