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
        var p1 = net.AddPlace<NormalPlace>("p1", initialTokens: 1);
        var p2 = net.AddPlace<NormalPlace>("p2");
        var p3 = net.AddPlace<NormalPlace>("p3");
        var t1 = net.AddTransition<AutomaticTransition>("t1");
        var t2 = net.AddTransition<AutomaticTransition>("t2");

        net.AddArc<NormalArc>(p1, t1);
        net.AddArc<NormalArc>(t1, p2);
        net.AddArc<NormalArc>(p2, t2);
        net.AddArc<NormalArc>(t2, p3);

        // Act
        net.FireTransition(t1);
        net.FireTransition(t2);

        // Assert
        p1.TokenCount.Should().Be(0);
        p2.TokenCount.Should().Be(0);
        p3.TokenCount.Should().Be(1);
    }

    [Fact]
    public void InhibitorArc_Should_BlockTransition_WhenThresholdExceeded()
    {
        // Arrange: p_control -> t1 -> p_out, with inhibitor from p_inhib
        var net = new PetriNet();
        var pControl = net.AddPlace<NormalPlace>("p_control", initialTokens: 1);
        var pInhib = net.AddPlace<NormalPlace>("p_inhib", initialTokens: 1);
        var pOut = net.AddPlace<NormalPlace>("p_out");
        var t1 = net.AddTransition<AutomaticTransition>("t1");

        net.AddArc<NormalArc>(pControl, t1);
        var inhibitor = net.AddArc<InhibitorArc>(pInhib, t1);
        inhibitor.InhibitorThreshold = 0; // Enabled only if p_inhib has 0 tokens
        net.AddArc<NormalArc>(t1, pOut);

        // Act & Assert: blocked while inhibitor place has tokens
        t1.IsEnabled().Should().BeFalse();

        // Remove inhibitor tokens
        pInhib.Clear();

        // Now should be enabled
        t1.IsEnabled().Should().BeTrue();

        // Fire and verify token movement
        net.FireTransition(t1);
        pControl.TokenCount.Should().Be(0);
        pOut.TokenCount.Should().Be(1);
    }

    [Fact]
    public void ReadArc_Should_NotConsumeTokens()
    {
        // Arrange: read arc input, normal output
        var net = new PetriNet();
        var pIn = net.AddPlace<NormalPlace>("p_in", initialTokens: 1);
        var pOut = net.AddPlace<NormalPlace>("p_out");
        var t1 = net.AddTransition<AutomaticTransition>("t1");

        net.AddArc<ReadArc>(pIn, t1);
        net.AddArc<NormalArc>(t1, pOut);

        // Act
        net.FireTransition(t1);

        // Assert: input token remains, output token added
        pIn.TokenCount.Should().Be(1);
        pOut.TokenCount.Should().Be(1);
    }

    [Fact]
    public void ResetArc_Should_ClearSourcePlace()
    {
        // Arrange: reset arc input, normal output
        var net = new PetriNet();
        var pIn = net.AddPlace<NormalPlace>("p_in", initialTokens: 3);
        var pOut = net.AddPlace<NormalPlace>("p_out");
        var t1 = net.AddTransition<AutomaticTransition>("t1");

        net.AddArc<ResetArc>(pIn, t1);
        net.AddArc<NormalArc>(t1, pOut);

        // Act
        net.FireTransition(t1);

        // Assert: source cleared, output produced
        pIn.TokenCount.Should().Be(0);
        pOut.TokenCount.Should().Be(1);
    }

    [Fact]
    public void WeightedArc_Should_RequireSufficientTokens()
    {
        // Arrange
        var net = new PetriNet();
        var pIn = net.AddPlace<NormalPlace>("p_in", initialTokens: 1);
        var pOut = net.AddPlace<NormalPlace>("p_out");
        var t1 = net.AddTransition<AutomaticTransition>("t1");

        var arc = net.AddArc<NormalArc>(pIn, t1);
        arc.Weight = 2; // Requires 2 tokens
        net.AddArc<NormalArc>(t1, pOut);

        // Act & Assert
        t1.IsEnabled().Should().BeFalse();
    }
}
