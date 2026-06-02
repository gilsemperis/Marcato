using System.Linq;
using FluentAssertions;
using Marcato.WorkflowNet.Serialization;
using Xunit;

namespace Marcato.WorkflowNet.Tests;

/// <summary>
/// Tests for <see cref="WorkflowDefinitionSerializer"/>: serializing the authoring model produces
/// clean YAML (no empty/default noise) that round-trips back through
/// <see cref="WorkflowDefinitionLoader.Parse"/> to an equivalent definition — and, when built,
/// yields a net with identical transition ids.
/// </summary>
public class WorkflowDefinitionSerializerTests
{
    // Decision + else, guard with an embedded double-quoted indexer — the round-trip's hardest case.
    private const string RoutingYaml = @"
name: routing-flow
version: 2
steps:
  - activity: Start
    name: start
  - decision: route
    branches:
      - when: '(bool)data[""ok""]'
        do:
          - activity: Yes
            name: yes-step
    else:
      do:
        - activity: No
          name: no-step
";

    private static WorkflowDefinitionLoader Loader() => new(new ActivityRegistry()
        .Register<WorkflowSerializationTests.NoOpActivity>("Start")
        .Register<WorkflowSerializationTests.NoOpActivity>("Yes")
        .Register<WorkflowSerializationTests.NoOpActivity>("No"));

    [Fact]
    public void Serialize_OmitsEmptyAndDefaultFields_ForSimpleActivity()
    {
        var def = new WorkflowDefinition
        {
            Name = "simple",
            Steps = { new StepDefinition { Activity = "Start", Name = "start" } }
        };

        var yaml = new WorkflowDefinitionSerializer().Serialize(def);

        yaml.Should().Contain("activity: Start");
        yaml.Should().Contain("name: start");
        // None of the optional/branching fields should leak in.
        yaml.Should().NotContain("branches");
        yaml.Should().NotContain("else");
        yaml.Should().NotContain("do:");
        yaml.Should().NotContain("maxRetries");
        yaml.Should().NotContain("with");
    }

    [Fact]
    public void Serialize_ThenParse_PreservesStructure()
    {
        var loader = Loader();
        var original = loader.Parse(RoutingYaml);

        var yaml = new WorkflowDefinitionSerializer().Serialize(original);
        var reparsed = loader.Parse(yaml);

        reparsed.Name.Should().Be("routing-flow");
        reparsed.Version.Should().Be(2);
        reparsed.Steps.Should().HaveCount(2);

        var decision = reparsed.Steps.Single(s => s.Decision == "route");
        decision.Branches.Should().ContainSingle();
        decision.Branches[0].When.Should().Be(@"(bool)data[""ok""]");
        decision.Branches[0].Do.Single().Name.Should().Be("yes-step");
        decision.Else!.Do.Single().Name.Should().Be("no-step");
    }

    [Fact]
    public void Serialize_RoundTrip_ProducesIdenticalNet()
    {
        var loader = Loader();

        var fromOriginal = loader.Load(RoutingYaml)
            .Transitions.Select(t => t.Id).OrderBy(x => x).ToList();

        var yaml = new WorkflowDefinitionSerializer().Serialize(loader.Parse(RoutingYaml));
        var fromRoundTrip = loader.Load(yaml)
            .Transitions.Select(t => t.Id).OrderBy(x => x).ToList();

        fromRoundTrip.Should().Equal(fromOriginal);
    }
}
