using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Marcato.WorkflowNet.Serialization;
using Xunit;

namespace Marcato.WorkflowNet.Tests;

/// <summary>
/// Tests for <see cref="WorkflowRegistryBuilder"/>: it loads a set of definitions into a registry,
/// orders them leaf-first so sub-workflow references resolve regardless of source order, and fails
/// loudly on duplicate names, dangling references, and dependency cycles. Reuses the shared test
/// activities from <see cref="WorkflowSerializationTests"/>.
/// </summary>
public class WorkflowRegistryBuilderTests
{
    private static ActivityRegistry Activities() => new ActivityRegistry()
        .Register<WorkflowSerializationTests.NoOpActivity>("ChildStep")
        .Register<WorkflowSerializationTests.NoOpActivity>("MiddleStep")
        .Register<WorkflowSerializationTests.NoOpActivity>("AfterChild")
        .Register<WorkflowSerializationTests.NoOpActivity>("Step");

    private const string ChildYaml = @"
name: child-wf
steps:
  - activity: ChildStep
    name: child-step
";

    private const string ParentYaml = @"
name: parent-wf
steps:
  - subWorkflow: child-wf
    name: call-child
  - activity: AfterChild
    name: after-child
";

    [Fact]
    public async Task Build_OrdersLeafFirst_SoParentResolvesChild_RegardlessOfSourceOrder()
    {
        var store = new InMemoryWorkflowEventLog();
        var engine = new WorkflowEngine(eventLog: store);

        // Parent added BEFORE child on purpose — the builder must topo-sort, not trust input order.
        var registry = new WorkflowRegistryBuilder(Activities(), engine: engine)
            .AddYaml(ParentYaml, ChildYaml)
            .Build();

        registry.TryGet("child-wf").Should().NotBeNull();
        registry.TryGet("parent-wf").Should().NotBeNull();

        var completed = await engine.ExecuteToCompletion(
            engine.CreateInstance(registry.Get("parent-wf"), "pw-001"));
        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var done = (await store.ReadInstanceAsync("pw-001")).OfType<TransitionCompletedEvent>()
            .Select(e => e.TransitionId).ToList();
        done.Should().Contain(new[] { "call-child", "after-child" });
    }

    [Fact]
    public void Build_ResolvesMultiLevelChain_InAnyOrder()
    {
        // a -> b -> c. Provide shuffled; leaf-first build must still succeed.
        const string a = @"
name: wf-a
steps:
  - subWorkflow: wf-b
    name: a-calls-b
";
        const string b = @"
name: wf-b
steps:
  - subWorkflow: wf-c
    name: b-calls-c
";
        const string c = @"
name: wf-c
steps:
  - activity: MiddleStep
    name: c-step
";
        var engine = new WorkflowEngine(eventLog: new InMemoryWorkflowEventLog());

        var registry = new WorkflowRegistryBuilder(Activities(), engine: engine)
            .AddYaml(b, a, c)   // deliberately out of dependency order
            .Build();

        registry.TryGet("wf-a").Should().NotBeNull();
        registry.TryGet("wf-b").Should().NotBeNull();
        registry.TryGet("wf-c").Should().NotBeNull();
    }

    [Fact]
    public void Build_Throws_OnDependencyCycle()
    {
        const string a = @"
name: cyc-a
steps:
  - subWorkflow: cyc-b
    name: a-b
";
        const string b = @"
name: cyc-b
steps:
  - subWorkflow: cyc-a
    name: b-a
";
        var engine = new WorkflowEngine(eventLog: new InMemoryWorkflowEventLog());

        var act = () => new WorkflowRegistryBuilder(Activities(), engine: engine)
            .AddYaml(a, b)
            .Build();

        act.Should().Throw<WorkflowDefinitionException>().WithMessage("*cycle*");
    }

    [Fact]
    public void Build_Throws_WhenSubWorkflowReferenceNotProvided()
    {
        var engine = new WorkflowEngine(eventLog: new InMemoryWorkflowEventLog());

        var act = () => new WorkflowRegistryBuilder(Activities(), engine: engine)
            .AddYaml(ParentYaml)   // references child-wf, but it's not supplied
            .Build();

        act.Should().Throw<WorkflowDefinitionException>()
            .WithMessage("*child-wf*no source provides*");
    }

    [Fact]
    public void Build_Throws_OnDuplicateWorkflowName()
    {
        var act = () => new WorkflowRegistryBuilder(Activities())
            .AddYaml(ChildYaml, ChildYaml)
            .Build();

        act.Should().Throw<WorkflowDefinitionException>()
            .WithMessage("*Duplicate workflow name 'child-wf'*");
    }

    [Fact]
    public void Build_Throws_WhenNoDefinitionsFound()
    {
        var act = () => new WorkflowRegistryBuilder(Activities())
            .AddSource(new StringWorkflowDefinitionSource())   // zero documents
            .Build();

        act.Should().Throw<WorkflowDefinitionException>().WithMessage("*No workflow definitions*");
    }

    [Fact]
    public async Task Build_LoadsFromDirectory_IgnoringNonYamlFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), "marcato-wfreg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "child.yaml"), ChildYaml);
            File.WriteAllText(Path.Combine(dir, "parent.yml"), ParentYaml);
            File.WriteAllText(Path.Combine(dir, "notes.txt"), "not a workflow");

            var store = new InMemoryWorkflowEventLog();
            var engine = new WorkflowEngine(eventLog: store);

            var registry = new WorkflowRegistryBuilder(Activities(), engine: engine)
                .AddDirectory(dir)
                .Build();

            registry.TryGet("child-wf").Should().NotBeNull();
            registry.TryGet("parent-wf").Should().NotBeNull();

            var completed = await engine.ExecuteToCompletion(
                engine.CreateInstance(registry.Get("parent-wf"), "pw-dir"));
            completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Build_Throws_WhenDirectoryMissing()
    {
        var missing = Path.Combine(Path.GetTempPath(), "marcato-does-not-exist-" + Guid.NewGuid().ToString("N"));

        var act = () => new WorkflowRegistryBuilder(Activities()).AddDirectory(missing).Build();

        act.Should().Throw<WorkflowDefinitionException>().WithMessage("*directory not found*");
    }
}
