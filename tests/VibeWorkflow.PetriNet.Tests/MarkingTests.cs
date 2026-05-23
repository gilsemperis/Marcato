using System.Linq;
using FluentAssertions;
using Xunit;

namespace VibeWorkflow.PetriNet.Tests;

public class MarkingTests
{
    [Fact]
    public void AddTokens_Should_IncreaseCount()
    {
        var place = new NormalPlace { Id = "p1" };
        var marking = new Marking();

        marking.AddTokens(place, 3);

        marking.CountAt(place).Should().Be(3);
        marking.HasTokens(place).Should().BeTrue();
    }

    [Fact]
    public void RemoveTokens_Should_DecreaseCount()
    {
        var place = new NormalPlace { Id = "p1" };
        var marking = new Marking();
        marking.AddTokens(place, 5);

        marking.RemoveTokens(place, 2);

        marking.CountAt(place).Should().Be(3);
    }

    [Fact]
    public void RemoveTokens_WithInsufficientTokens_Should_Throw()
    {
        var place = new NormalPlace { Id = "p1" };
        var marking = new Marking();
        marking.AddTokens(place, 2);

        var act = () => marking.RemoveTokens(place, 5);
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*only 2 available*");
    }

    [Fact]
    public void Add_Should_PlaceSpecificToken()
    {
        var place = new NormalPlace { Id = "p1" };
        var marking = new Marking();
        var token = new Token();

        marking.Add(place, token);

        marking.TokensAt(place).Should().Contain(token);
    }

    [Fact]
    public void Remove_Should_RemoveSpecificToken()
    {
        var place = new NormalPlace { Id = "p1" };
        var marking = new Marking();
        var token = new Token();
        marking.Add(place, token);

        var removed = marking.Remove(place, token);

        removed.Should().BeTrue();
        marking.TokensAt(place).Should().NotContain(token);
    }

    [Fact]
    public void Capacity_Should_LimitTokens()
    {
        var place = new NormalPlace { Id = "p1", Capacity = 3 };
        var marking = new Marking();
        marking.AddTokens(place, 2);

        marking.Add(place, new Token());            // reaches capacity 3
        marking.CountAt(place).Should().Be(3);

        var act = () => marking.Add(place, new Token());
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*exceed capacity*");
    }

    [Fact]
    public void Capacity_Zero_Should_BeUnlimited()
    {
        var place = new NormalPlace { Id = "p1", Capacity = 0 };
        var marking = new Marking();

        marking.AddTokens(place, 1000);

        marking.CountAt(place).Should().Be(1000);
    }

    [Fact]
    public void Clear_Should_RemoveAllTokens()
    {
        var place = new NormalPlace { Id = "p1" };
        var marking = new Marking();
        marking.AddTokens(place, 10);

        marking.Clear(place);

        marking.CountAt(place).Should().Be(0);
        marking.HasTokens(place).Should().BeFalse();
    }

    [Fact]
    public void TokensAt_CanFilterByTypeName()
    {
        var place = new NormalPlace { Id = "p1" };
        var marking = new Marking();
        var orderToken1 = new Token("OrderToken");
        var orderToken2 = new Token("OrderToken");
        var approvalToken = new Token("ApprovalToken");

        marking.Add(place, orderToken1);
        marking.Add(place, orderToken2);
        marking.Add(place, approvalToken);

        var orderTokens = marking.TokensAt(place)
            .Where(t => t.Data.TypeName == "OrderToken")
            .ToList();

        orderTokens.Should().HaveCount(2);
        orderTokens.Should().Contain(orderToken1);
        orderTokens.Should().Contain(orderToken2);
        orderTokens.Should().NotContain(approvalToken);
    }

    [Fact]
    public void TokensAt_CanFilterByPredicate()
    {
        var place = new NormalPlace { Id = "p1" };
        var marking = new Marking();

        var token1 = new Token();
        token1.Data.SetValue("value", 100);
        var token2 = new Token();
        token2.Data.SetValue("value", 200);
        var token3 = new Token();
        token3.Data.SetValue("value", 50);

        marking.Add(place, token1);
        marking.Add(place, token2);
        marking.Add(place, token3);

        var highValueTokens = marking.TokensAt(place)
            .Where(t => t.Data.TryGetValue<int>("value", out var val) && val > 75)
            .ToList();

        highValueTokens.Should().HaveCount(2);
        highValueTokens.Should().Contain(token1);
        highValueTokens.Should().Contain(token2);
        highValueTokens.Should().NotContain(token3);
    }

    [Fact]
    public void OccupiedPlaces_Should_ListPlacesWithTokens()
    {
        var p1 = new NormalPlace { Id = "p1" };
        var p2 = new NormalPlace { Id = "p2" };
        var p3 = new NormalPlace { Id = "p3" };
        var marking = new Marking();
        marking.AddTokens(p1, 1);
        marking.AddTokens(p3, 2);

        var occupied = marking.OccupiedPlaces();

        occupied.Should().BeEquivalentTo(new[] { p1, p3 });
        occupied.Should().NotContain(p2);
    }

    [Fact]
    public void Clone_Should_BeIndependent()
    {
        var place = new NormalPlace { Id = "p1" };
        var marking = new Marking();
        marking.AddTokens(place, 2);

        var clone = marking.Clone();
        clone.AddTokens(place, 3);

        marking.CountAt(place).Should().Be(2);
        clone.CountAt(place).Should().Be(5);
    }
}
