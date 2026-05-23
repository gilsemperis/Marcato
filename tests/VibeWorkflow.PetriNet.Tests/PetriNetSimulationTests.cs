using FluentAssertions;
using Xunit;

namespace VibeWorkflow.PetriNet.Tests;

public class PetriNetSimulationTests
{
    [Fact]
    public void Simulate_SequentialNet_Should_Complete()
    {
        // Arrange: p1 -> t1 -> p2 -> t2 -> p3 (p3 terminal)
        var net = new PetriNet();
        var p1 = net.AddPlace<NormalPlace>("p1");
        var p2 = net.AddPlace<NormalPlace>("p2");
        var p3 = net.AddPlace<NormalPlace>("p3");
        var t1 = net.AddTransition<AutomaticTransition>("t1");
        var t2 = net.AddTransition<AutomaticTransition>("t2");

        net.AddArc<NormalArc>(p1, t1);
        net.AddArc<NormalArc>(t1, p2);
        net.AddArc<NormalArc>(p2, t2);
        net.AddArc<NormalArc>(t2, p3);

        var marking = new Marking();
        marking.AddTokens(p1, 1);

        // Act
        var result = net.Simulate(marking);

        // Assert
        result.IsCompleted.Should().BeTrue();
        result.IsDeadlocked.Should().BeFalse();
        result.MaxStepsReached.Should().BeFalse();
        result.StepsExecuted.Should().Be(2);
        result.FiredTransitions.Should().ContainInOrder("t1", "t2");
        result.FinalMarking["p1"].Should().Be(0);
        result.FinalMarking["p2"].Should().Be(0);
        result.FinalMarking["p3"].Should().Be(1);
    }

    [Fact]
    public void Simulate_LoopNet_Should_StopAtMaxSteps()
    {
        // Arrange: p1 -> t1 -> p1 (infinite loop)
        var net = new PetriNet();
        var p1 = net.AddPlace<NormalPlace>("p1");
        var t1 = net.AddTransition<AutomaticTransition>("t1");

        net.AddArc<NormalArc>(p1, t1);
        net.AddArc<NormalArc>(t1, p1);

        var marking = new Marking();
        marking.AddTokens(p1, 1);

        // Act
        var result = net.Simulate(marking, maxSteps: 3);

        // Assert
        result.MaxStepsReached.Should().BeTrue();
        result.StepsExecuted.Should().Be(3);
        result.FiredTransitions.Should().HaveCount(3);
        result.IsCompleted.Should().BeFalse();
        result.IsDeadlocked.Should().BeFalse();
        result.FinalMarking["p1"].Should().Be(1);
    }

    [Fact]
    public void Simulate_Deadlock_Should_BeDetected()
    {
        // Arrange: p1 has token but no enabled transitions
        var net = new PetriNet();
        var p1 = net.AddPlace<NormalPlace>("p1");
        var p2 = net.AddPlace<NormalPlace>("p2");
        var t1 = net.AddTransition<AutomaticTransition>("t1");

        // Transition cannot fire because p2 has no tokens (required input)
        net.AddArc<NormalArc>(p1, t1);
        net.AddArc<NormalArc>(p2, t1);

        var marking = new Marking();
        marking.AddTokens(p1, 1);

        // Act
        var result = net.Simulate(marking);

        // Assert
        result.IsDeadlocked.Should().BeTrue();
        result.IsCompleted.Should().BeFalse();
        result.MaxStepsReached.Should().BeFalse();
        result.StepsExecuted.Should().Be(0);
    }
}
