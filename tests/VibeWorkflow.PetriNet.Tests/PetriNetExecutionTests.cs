using FluentAssertions;
using Xunit;

namespace VibeWorkflow.PetriNet.Tests;

public class PetriNetExecutionTests
{
    [Fact]
    public void SequentialTransitions_Should_MoveTokensThroughNet()
    {
        // Arrange: p1 -> t1 -> p2 -> t2 -> p3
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
        net.FireTransition(t1, marking);
        net.FireTransition(t2, marking);

        // Assert
        marking.CountAt(p1).Should().Be(0);
        marking.CountAt(p2).Should().Be(0);
        marking.CountAt(p3).Should().Be(1);
    }

    [Fact]
    public void InhibitorArc_Should_BlockTransition_WhenThresholdExceeded()
    {
        // Arrange: p_control -> t1 -> p_out, with inhibitor from p_inhib
        var net = new PetriNet();
        var pControl = net.AddPlace<NormalPlace>("p_control");
        var pInhib = net.AddPlace<NormalPlace>("p_inhib");
        var pOut = net.AddPlace<NormalPlace>("p_out");
        var t1 = net.AddTransition<AutomaticTransition>("t1");

        net.AddArc<NormalArc>(pControl, t1);
        var inhibitor = net.AddArc<InhibitorArc>(pInhib, t1);
        inhibitor.InhibitorThreshold = 0; // Enabled only if p_inhib has 0 tokens
        net.AddArc<NormalArc>(t1, pOut);

        var marking = new Marking();
        marking.AddTokens(pControl, 1);
        marking.AddTokens(pInhib, 1);

        // Act & Assert: blocked while inhibitor place has tokens
        t1.IsEnabled(marking).Should().BeFalse();

        // Remove inhibitor tokens
        marking.Clear(pInhib);

        // Now should be enabled
        t1.IsEnabled(marking).Should().BeTrue();

        // Fire and verify token movement
        net.FireTransition(t1, marking);
        marking.CountAt(pControl).Should().Be(0);
        marking.CountAt(pOut).Should().Be(1);
    }

    [Fact]
    public void ReadArc_Should_NotConsumeTokens()
    {
        // Arrange: read arc input, normal output
        var net = new PetriNet();
        var pIn = net.AddPlace<NormalPlace>("p_in");
        var pOut = net.AddPlace<NormalPlace>("p_out");
        var t1 = net.AddTransition<AutomaticTransition>("t1");

        net.AddArc<ReadArc>(pIn, t1);
        net.AddArc<NormalArc>(t1, pOut);

        var marking = new Marking();
        marking.AddTokens(pIn, 1);

        // Act
        net.FireTransition(t1, marking);

        // Assert: input token remains, output token added
        marking.CountAt(pIn).Should().Be(1);
        marking.CountAt(pOut).Should().Be(1);
    }

    [Fact]
    public void ResetArc_Should_ClearSourcePlace_WhenTriggeredByNormalArc()
    {
        // Arrange: a normal-arc trigger gates the transition; a reset arc drains p_in.
        var net = new PetriNet();
        var pIn = net.AddPlace<NormalPlace>("p_in");
        var pTrigger = net.AddPlace<NormalPlace>("p_trigger");
        var pOut = net.AddPlace<NormalPlace>("p_out");
        var t1 = net.AddTransition<AutomaticTransition>("t1");

        net.AddArc<NormalArc>(pTrigger, t1);
        net.AddArc<ResetArc>(pIn, t1);
        net.AddArc<NormalArc>(t1, pOut);

        var marking = new Marking();
        marking.AddTokens(pIn, 3);
        marking.AddTokens(pTrigger, 1);

        // Act
        net.FireTransition(t1, marking);

        // Assert: reset place fully drained, trigger consumed, output produced
        marking.CountAt(pIn).Should().Be(0);
        marking.CountAt(pTrigger).Should().Be(0);
        marking.CountAt(pOut).Should().Be(1);
    }

    [Fact]
    public void ResetArc_Should_NotGateEnabling_WhenResetPlaceEmpty()
    {
        // Arrange: reset place is empty; transition must still be enabled and fire,
        // clearing nothing (previously this configuration deadlocked the transition).
        var net = new PetriNet();
        var pEmpty = net.AddPlace<NormalPlace>("p_empty"); // 0 tokens
        var pTrigger = net.AddPlace<NormalPlace>("p_trigger");
        var pOut = net.AddPlace<NormalPlace>("p_out");
        var t1 = net.AddTransition<AutomaticTransition>("t1");

        net.AddArc<NormalArc>(pTrigger, t1);
        net.AddArc<ResetArc>(pEmpty, t1);
        net.AddArc<NormalArc>(t1, pOut);

        var marking = new Marking();
        marking.AddTokens(pTrigger, 1);

        // Act & Assert
        t1.IsEnabled(marking).Should().BeTrue();
        net.FireTransition(t1, marking);
        marking.CountAt(pEmpty).Should().Be(0);
        marking.CountAt(pOut).Should().Be(1);
    }

    [Fact]
    public void ResetOnlyTransition_Should_NotBeEnabled()
    {
        // Arrange: a transition whose only input is a reset arc has no real trigger
        // and must never be enabled (otherwise it would fire perpetually).
        var net = new PetriNet();
        var pIn = net.AddPlace<NormalPlace>("p_in");
        var pOut = net.AddPlace<NormalPlace>("p_out");
        var t1 = net.AddTransition<AutomaticTransition>("t1");

        net.AddArc<ResetArc>(pIn, t1);
        net.AddArc<NormalArc>(t1, pOut);

        var marking = new Marking();
        marking.AddTokens(pIn, 3);

        // Act & Assert
        t1.IsEnabled(marking).Should().BeFalse();
    }

    [Fact]
    public void WeightedArc_Should_RequireSufficientTokens()
    {
        // Arrange
        var net = new PetriNet();
        var pIn = net.AddPlace<NormalPlace>("p_in");
        var pOut = net.AddPlace<NormalPlace>("p_out");
        var t1 = net.AddTransition<AutomaticTransition>("t1");

        var arc = net.AddArc<NormalArc>(pIn, t1);
        arc.Weight = 2; // Requires 2 tokens
        net.AddArc<NormalArc>(t1, pOut);

        var marking = new Marking();
        marking.AddTokens(pIn, 1);

        // Act & Assert
        t1.IsEnabled(marking).Should().BeFalse();
    }

    [Fact]
    public void MultipleInputPlaces_Should_SynchronizeAndConsumeAllTokens()
    {
        // Arrange: AND-join pattern (p1, p2) -> t1 -> p_out
        var net = new PetriNet();
        var p1 = net.AddPlace<NormalPlace>("p1");
        var p2 = net.AddPlace<NormalPlace>("p2");
        var pOut = net.AddPlace<NormalPlace>("p_out");
        var t1 = net.AddTransition<AutomaticTransition>("t1");

        net.AddArc<NormalArc>(p1, t1);
        net.AddArc<NormalArc>(p2, t1);
        net.AddArc<NormalArc>(t1, pOut);

        var marking = new Marking();
        marking.AddTokens(p1, 1);
        marking.AddTokens(p2, 1);

        // Act & Assert: transition enabled when ALL inputs have tokens
        t1.IsEnabled(marking).Should().BeTrue();

        // Fire the transition
        net.FireTransition(t1, marking);

        // Assert: ALL input tokens consumed, output token produced
        marking.CountAt(p1).Should().Be(0);
        marking.CountAt(p2).Should().Be(0);
        marking.CountAt(pOut).Should().Be(1);
    }

    [Fact]
    public void MultipleInputPlaces_Should_NotBeEnabled_WhenAnyInputLacksTokens()
    {
        // Arrange: AND-join with one empty input
        var net = new PetriNet();
        var p1 = net.AddPlace<NormalPlace>("p1");
        var p2 = net.AddPlace<NormalPlace>("p2"); // No tokens
        var pOut = net.AddPlace<NormalPlace>("p_out");
        var t1 = net.AddTransition<AutomaticTransition>("t1");

        net.AddArc<NormalArc>(p1, t1);
        net.AddArc<NormalArc>(p2, t1);
        net.AddArc<NormalArc>(t1, pOut);

        var marking = new Marking();
        marking.AddTokens(p1, 1);

        // Act & Assert: NOT enabled when any input lacks tokens
        t1.IsEnabled(marking).Should().BeFalse();
    }

    [Fact]
    public void MultipleInputPlaces_WithWeights_Should_RequireAllTokensPresent()
    {
        // Arrange: weighted AND-join requiring 2 tokens from p1 and 3 from p2
        var net = new PetriNet();
        var p1 = net.AddPlace<NormalPlace>("p1");
        var p2 = net.AddPlace<NormalPlace>("p2");
        var pOut = net.AddPlace<NormalPlace>("p_out");
        var t1 = net.AddTransition<AutomaticTransition>("t1");

        var arc1 = net.AddArc<NormalArc>(p1, t1);
        arc1.Weight = 2;
        var arc2 = net.AddArc<NormalArc>(p2, t1);
        arc2.Weight = 3;
        net.AddArc<NormalArc>(t1, pOut);

        var marking = new Marking();
        marking.AddTokens(p1, 2);
        marking.AddTokens(p2, 3);

        // Act & Assert: enabled with sufficient tokens in both places
        t1.IsEnabled(marking).Should().BeTrue();

        // Fire and verify correct consumption
        net.FireTransition(t1, marking);

        marking.CountAt(p1).Should().Be(0);
        marking.CountAt(p2).Should().Be(0);
        marking.CountAt(pOut).Should().Be(1);
    }
}
