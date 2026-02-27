using FluentAssertions;
using Xunit;

namespace VibeWorkflow.PetriNet.Tests;

public class PlaceTests
{
    [Fact]
    public void AddTokens_Should_IncreaseTokenCount()
    {
        // Arrange
        var place = new NormalPlace { Id = "p1" };

        // Act
        place.AddTokens(3);

        // Assert
        place.TokenCount.Should().Be(3);
        place.HasTokens().Should().BeTrue();
    }

    [Fact]
    public void RemoveTokens_Should_DecreaseTokenCount()
    {
        // Arrange
        var place = new NormalPlace { Id = "p1" };
        place.AddTokens(5);

        // Act
        place.RemoveTokens(2);

        // Assert
        place.TokenCount.Should().Be(3);
    }

    [Fact]
    public void RemoveTokens_WithInsufficientTokens_Should_ThrowException()
    {
        // Arrange
        var place = new NormalPlace { Id = "p1" };
        place.AddTokens(2);

        // Act & Assert
        var act = () => place.RemoveTokens(5);
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*only 2 available*");
    }

    [Fact]
    public void AddToken_Should_SetCurrentPlace()
    {
        // Arrange
        var place = new NormalPlace { Id = "p1" };
        var token = new Token();

        // Act
        place.AddToken(token);

        // Assert
        token.CurrentPlace.Should().Be(place);
        place.Tokens.Should().Contain(token);
    }

    [Fact]
    public void RemoveToken_Should_ClearCurrentPlace()
    {
        // Arrange
        var place = new NormalPlace { Id = "p1" };
        var token = new Token();
        place.AddToken(token);

        // Act
        var removed = place.RemoveToken(token);

        // Assert
        removed.Should().BeTrue();
        token.CurrentPlace.Should().BeNull();
        place.Tokens.Should().NotContain(token);
    }

    [Fact]
    public void Capacity_Should_LimitTokens()
    {
        // Arrange
        var place = new NormalPlace { Id = "p1", Capacity = 3 };
        place.AddTokens(2);

        // Act & Assert
        place.CanAcceptTokens(1).Should().BeTrue();
        place.CanAcceptTokens(2).Should().BeFalse();

        var act = () => place.AddTokens(2);
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*exceed capacity*");
    }

    [Fact]
    public void Capacity_Zero_Should_BeUnlimited()
    {
        // Arrange
        var place = new NormalPlace { Id = "p1", Capacity = 0 };

        // Act
        place.AddTokens(1000);

        // Assert
        place.TokenCount.Should().Be(1000);
        place.CanAcceptTokens(1000).Should().BeTrue();
    }

    [Fact]
    public void Clear_Should_RemoveAllTokens()
    {
        // Arrange
        var place = new NormalPlace { Id = "p1" };
        place.AddTokens(10);

        // Act
        place.Clear();

        // Assert
        place.TokenCount.Should().Be(0);
        place.HasTokens().Should().BeFalse();
    }

    [Fact]
    public void GetTokensOfType_Should_FilterByTypeName()
    {
        // Arrange
        var place = new NormalPlace { Id = "p1" };
        var orderToken1 = new Token("OrderToken");
        var orderToken2 = new Token("OrderToken");
        var approvalToken = new Token("ApprovalToken");

        place.AddToken(orderToken1);
        place.AddToken(orderToken2);
        place.AddToken(approvalToken);

        // Act
        var orderTokens = place.GetTokensOfType("OrderToken").ToList();

        // Assert
        orderTokens.Should().HaveCount(2);
        orderTokens.Should().Contain(orderToken1);
        orderTokens.Should().Contain(orderToken2);
        orderTokens.Should().NotContain(approvalToken);
    }

    [Fact]
    public void GetTokensWhere_Should_FilterByPredicate()
    {
        // Arrange
        var place = new NormalPlace { Id = "p1" };
        
        var token1 = new Token();
        token1.Data.SetValue("value", 100);
        
        var token2 = new Token();
        token2.Data.SetValue("value", 200);
        
        var token3 = new Token();
        token3.Data.SetValue("value", 50);

        place.AddToken(token1);
        place.AddToken(token2);
        place.AddToken(token3);

        // Act
        var highValueTokens = place.GetTokensWhere(t => 
            t.Data.TryGetValue<int>("value", out var val) && val > 75
        ).ToList();

        // Assert
        highValueTokens.Should().HaveCount(2);
        highValueTokens.Should().Contain(token1);
        highValueTokens.Should().Contain(token2);
        highValueTokens.Should().NotContain(token3);
    }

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
