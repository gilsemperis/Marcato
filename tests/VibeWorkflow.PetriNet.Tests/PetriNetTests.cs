using FluentAssertions;
using Xunit;

namespace VibeWorkflow.PetriNet.Tests;

public class PetriNetTests
{
    [Fact]
    public void AddPlace_Should_AddPlaceToNet()
    {
        // Arrange
        var net = new PetriNet { Name = "TestNet" };

        // Act
        var place = net.AddPlace<NormalPlace>("p1");

        // Assert
        net.Places.Should().HaveCount(1);
        net.Places.Should().Contain(place);
        place.ParentNet.Should().Be(net);
    }

    [Fact]
    public void AddPlace_WithDuplicateId_Should_ThrowException()
    {
        // Arrange
        var net = new PetriNet();
        net.AddPlace<NormalPlace>("p1");

        // Act & Assert
        var act = () => net.AddPlace<NormalPlace>("p1");
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*already exists*");
    }

    [Fact]
    public void AddPlace_WithInitialTokens_Should_CreateTokens()
    {
        // Arrange
        var net = new PetriNet();

        // Act
        var place = net.AddPlace<NormalPlace>("p1", initialTokens: 3);

        // Assert
        place.TokenCount.Should().Be(3);
    }

    [Fact]
    public void AddTransition_Should_AddTransitionToNet()
    {
        // Arrange
        var net = new PetriNet();

        // Act
        var transition = net.AddTransition<AutomaticTransition>("t1");

        // Assert
        net.Transitions.Should().HaveCount(1);
        net.Transitions.Should().Contain(transition);
        transition.ParentNet.Should().Be(net);
    }

    [Fact]
    public void AddArc_Should_ConnectNodes()
    {
        // Arrange
        var net = new PetriNet();
        var place = net.AddPlace<NormalPlace>("p1");
        var transition = net.AddTransition<AutomaticTransition>("t1");

        // Act
        var arc = net.AddArc<NormalArc>(place, transition);

        // Assert
        net.Arcs.Should().HaveCount(1);
        arc.Source.Should().Be(place);
        arc.Target.Should().Be(transition);
        place.OutgoingArcs.Should().Contain(arc);
        transition.IncomingArcs.Should().Contain(arc);
    }

    [Fact]
    public void AddArc_ByIds_Should_Work()
    {
        // Arrange
        var net = new PetriNet();
        net.AddPlace<NormalPlace>("p1");
        net.AddTransition<AutomaticTransition>("t1");

        // Act
        var arc = net.AddArc<NormalArc>("p1", "t1", weight: 2);

        // Assert
        arc.Weight.Should().Be(2);
        arc.Source.Id.Should().Be("p1");
        arc.Target.Id.Should().Be("t1");
    }

    [Fact]
    public void AddArc_BetweenSameNodeTypes_Should_ThrowException()
    {
        // Arrange
        var net = new PetriNet();
        var p1 = net.AddPlace<NormalPlace>("p1");
        var p2 = net.AddPlace<NormalPlace>("p2");

        // Act & Assert
        var act = () => net.AddArc<NormalArc>(p1, p2);
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*must connect Place to Transition*");
    }

    [Fact]
    public void RemovePlace_Should_RemovePlaceAndConnectedArcs()
    {
        // Arrange
        var net = new PetriNet();
        var place = net.AddPlace<NormalPlace>("p1");
        var transition = net.AddTransition<AutomaticTransition>("t1");
        net.AddArc<NormalArc>(place, transition);

        // Act
        var removed = net.RemovePlace(place);

        // Assert
        removed.Should().BeTrue();
        net.Places.Should().BeEmpty();
        net.Arcs.Should().BeEmpty();
        place.ParentNet.Should().BeNull();
    }

    [Fact]
    public void RemoveTransition_Should_RemoveTransitionAndConnectedArcs()
    {
        // Arrange
        var net = new PetriNet();
        var place = net.AddPlace<NormalPlace>("p1");
        var transition = net.AddTransition<AutomaticTransition>("t1");
        net.AddArc<NormalArc>(place, transition);

        // Act
        var removed = net.RemoveTransition(transition);

        // Assert
        removed.Should().BeTrue();
        net.Transitions.Should().BeEmpty();
        net.Arcs.Should().BeEmpty();
    }

    [Fact]
    public void GetNode_Should_ReturnNode()
    {
        // Arrange
        var net = new PetriNet();
        var place = net.AddPlace<NormalPlace>("p1");
        var transition = net.AddTransition<AutomaticTransition>("t1");

        // Act & Assert
        net.GetNode("p1").Should().Be(place);
        net.GetNode("t1").Should().Be(transition);
    }

    [Fact]
    public void GetNode_WithInvalidId_Should_ThrowException()
    {
        // Arrange
        var net = new PetriNet();

        // Act & Assert
        var act = () => net.GetNode("missing");
        act.Should().Throw<KeyNotFoundException>();
    }

    [Fact]
    public void IsEnabled_Should_ReturnTrueWhenTransitionCanFire()
    {
        // Arrange
        var net = new PetriNet();
        var p1 = net.AddPlace<NormalPlace>("p1", initialTokens: 1);
        var t1 = net.AddTransition<AutomaticTransition>("t1");
        net.AddArc<NormalArc>(p1, t1);

        // Act & Assert
        net.IsEnabled(t1).Should().BeTrue();
    }

    [Fact]
    public void IsEnabled_Should_ReturnFalseWhenTransitionCannotFire()
    {
        // Arrange
        var net = new PetriNet();
        var p1 = net.AddPlace<NormalPlace>("p1"); // No tokens
        var t1 = net.AddTransition<AutomaticTransition>("t1");
        net.AddArc<NormalArc>(p1, t1);

        // Act & Assert
        net.IsEnabled(t1).Should().BeFalse();
    }

    [Fact]
    public void GetEnabledTransitions_Should_ReturnOnlyEnabledTransitions()
    {
        // Arrange
        var net = new PetriNet();
        var p1 = net.AddPlace<NormalPlace>("p1", initialTokens: 1);
        var p2 = net.AddPlace<NormalPlace>("p2"); // No tokens
        var t1 = net.AddTransition<AutomaticTransition>("t1");
        var t2 = net.AddTransition<AutomaticTransition>("t2");
        net.AddArc<NormalArc>(p1, t1);
        net.AddArc<NormalArc>(p2, t2);

        // Act
        var enabled = net.GetEnabledTransitions().ToList();

        // Assert
        enabled.Should().HaveCount(1);
        enabled.Should().Contain(t1);
        enabled.Should().NotContain(t2);
    }

    [Fact]
    public void FireTransition_Should_MoveTokens()
    {
        // Arrange
        var net = new PetriNet();
        var p1 = net.AddPlace<NormalPlace>("p1", initialTokens: 1);
        var p2 = net.AddPlace<NormalPlace>("p2");
        var t1 = net.AddTransition<AutomaticTransition>("t1");
        net.AddArc<NormalArc>(p1, t1);
        net.AddArc<NormalArc>(t1, p2);

        // Act
        net.FireTransition(t1);

        // Assert
        p1.TokenCount.Should().Be(0);
        p2.TokenCount.Should().Be(1);
    }

    [Fact]
    public void GetMarking_Should_ReturnTokenDistribution()
    {
        // Arrange
        var net = new PetriNet();
        var p1 = net.AddPlace<NormalPlace>("p1", initialTokens: 2);
        var p2 = net.AddPlace<NormalPlace>("p2", initialTokens: 3);

        // Act
        var marking = net.GetMarking();

        // Assert
        marking.Should().ContainKey("p1").WhoseValue.Should().Be(2);
        marking.Should().ContainKey("p2").WhoseValue.Should().Be(3);
    }

    [Fact]
    public void SetMarking_Should_UpdateTokenDistribution()
    {
        // Arrange
        var net = new PetriNet();
        var p1 = net.AddPlace<NormalPlace>("p1", initialTokens: 2);
        var p2 = net.AddPlace<NormalPlace>("p2");

        var newMarking = new Dictionary<string, int>
        {
            { "p1", 0 },
            { "p2", 5 }
        };

        // Act
        net.SetMarking(newMarking);

        // Assert
        p1.TokenCount.Should().Be(0);
        p2.TokenCount.Should().Be(5);
    }

    [Fact]
    public void Validate_Should_IdentifyIsolatedNodes()
    {
        // Arrange
        var net = new PetriNet();
        net.AddPlace<NormalPlace>("isolated");

        // Act
        var result = net.Validate();

        // Assert
        result.IsValid.Should().BeFalse();
        result.Issues.Should().Contain(issue => issue.Contains("isolated"));
    }

    [Fact]
    public void Validate_Should_IdentifyTransitionsWithoutInputs()
    {
        // Arrange
        var net = new PetriNet();
        var t1 = net.AddTransition<AutomaticTransition>("t1");
        var p1 = net.AddPlace<NormalPlace>("p1");
        net.AddArc<NormalArc>(t1, p1); // Only output

        // Act
        var result = net.Validate();

        // Assert
        result.IsValid.Should().BeFalse();
        result.Issues.Should().Contain(issue => issue.Contains("no input places"));
    }

    [Fact]
    public void Validate_ValidNet_Should_ReturnTrue()
    {
        // Arrange
        var net = new PetriNet();
        var p1 = net.AddPlace<NormalPlace>("p1");
        var p2 = net.AddPlace<NormalPlace>("p2");
        var t1 = net.AddTransition<AutomaticTransition>("t1");
        net.AddArc<NormalArc>(p1, t1);
        net.AddArc<NormalArc>(t1, p2);

        // Act
        var result = net.Validate();

        // Assert
        result.IsValid.Should().BeTrue();
        result.Issues.Should().BeEmpty();
    }
}
