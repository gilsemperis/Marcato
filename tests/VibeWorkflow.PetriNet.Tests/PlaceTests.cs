using FluentAssertions;
using Xunit;

namespace VibeWorkflow.PetriNet.Tests;

public class PlaceTests
{
    [Fact]
    public void SourcePlace_IsWFNetSource_Should_ReturnTrueWhenNoIncomingArcs()
    {
        // Arrange
        var place = new SourcePlace { Id = "start" };

        // Act & Assert
        place.IsWFNetSource().Should().BeTrue();
    }

    [Fact]
    public void SinkPlace_IsWFNetSink_Should_ReturnTrueWhenNoOutgoingArcs()
    {
        // Arrange
        var place = new SinkPlace { Id = "end" };

        // Act & Assert
        place.IsWFNetSink().Should().BeTrue();
    }

    [Fact]
    public void ImplicitPlace_Should_HavePatternContext()
    {
        // Arrange & Act
        var place = new ImplicitPlace
        {
            Id = "implicit1",
            PatternContext = "Generated for parallel split"
        };

        // Assert
        place.PatternContext.Should().Be("Generated for parallel split");
    }
}
