using FluentAssertions;
using Xunit;

namespace VibeWorkflow.PetriNet.Tests;

public class TokenDataTests
{
    [Fact]
    public void SetValue_And_GetValue_Should_Work()
    {
        // Arrange
        var tokenData = new TokenData();

        // Act
        tokenData.SetValue("name", "Alice");
        tokenData.SetValue("age", 30);
        tokenData.SetValue("isActive", true);

        // Assert
        tokenData.GetValue<string>("name").Should().Be("Alice");
        tokenData.GetValue<int>("age").Should().Be(30);
        tokenData.GetValue<bool>("isActive").Should().BeTrue();
    }

    [Fact]
    public void GetValue_WithMissingKey_Should_ThrowException()
    {
        // Arrange
        var tokenData = new TokenData();

        // Act & Assert
        var act = () => tokenData.GetValue<string>("missing");
        act.Should().Throw<KeyNotFoundException>()
            .WithMessage("*missing*");
    }

    [Fact]
    public void TryGetValue_WithExistingKey_Should_ReturnTrue()
    {
        // Arrange
        var tokenData = new TokenData();
        tokenData.SetValue("count", 42);

        // Act
        var result = tokenData.TryGetValue<int>("count", out var value);

        // Assert
        result.Should().BeTrue();
        value.Should().Be(42);
    }

    [Fact]
    public void TryGetValue_WithMissingKey_Should_ReturnFalse()
    {
        // Arrange
        var tokenData = new TokenData();

        // Act
        var result = tokenData.TryGetValue<string>("missing", out var value);

        // Assert
        result.Should().BeFalse();
        value.Should().BeNull();
    }

    [Fact]
    public void HasValue_Should_ReturnCorrectResults()
    {
        // Arrange
        var tokenData = new TokenData();
        tokenData.SetValue("exists", "value");

        // Act & Assert
        tokenData.HasValue("exists").Should().BeTrue();
        tokenData.HasValue("missing").Should().BeFalse();
    }

    [Fact]
    public void RemoveValue_Should_RemoveProperty()
    {
        // Arrange
        var tokenData = new TokenData();
        tokenData.SetValue("temp", "value");

        // Act
        var removed = tokenData.RemoveValue("temp");

        // Assert
        removed.Should().BeTrue();
        tokenData.HasValue("temp").Should().BeFalse();
    }

    [Fact]
    public void TypeName_Should_BeSettable()
    {
        // Arrange
        var tokenData = new TokenData { TypeName = "OrderToken" };

        // Act & Assert
        tokenData.TypeName.Should().Be("OrderToken");
    }

    [Fact]
    public void Clone_Should_CreateIndependentCopy()
    {
        // Arrange
        var original = new TokenData { TypeName = "TestToken" };
        original.SetValue("value", 100);

        // Act
        var clone = original.Clone();
        clone.SetValue("value", 200);
        clone.SetValue("newValue", "added");

        // Assert
        clone.TypeName.Should().Be(original.TypeName);
        original.GetValue<int>("value").Should().Be(100);
        clone.GetValue<int>("value").Should().Be(200);
        original.HasValue("newValue").Should().BeFalse();
        clone.HasValue("newValue").Should().BeTrue();
    }

    [Fact]
    public void Count_Should_ReturnNumberOfProperties()
    {
        // Arrange
        var tokenData = new TokenData();

        // Act
        tokenData.SetValue("a", 1);
        tokenData.SetValue("b", 2);
        tokenData.SetValue("c", 3);

        // Assert
        tokenData.Count.Should().Be(3);
    }

    [Fact]
    public void Clear_Should_RemoveAllProperties()
    {
        // Arrange
        var tokenData = new TokenData();
        tokenData.SetValue("a", 1);
        tokenData.SetValue("b", 2);

        // Act
        tokenData.Clear();

        // Assert
        tokenData.Count.Should().Be(0);
        tokenData.HasValue("a").Should().BeFalse();
        tokenData.HasValue("b").Should().BeFalse();
    }

    [Fact]
    public void Keys_Should_ReturnAllPropertyKeys()
    {
        // Arrange
        var tokenData = new TokenData();
        tokenData.SetValue("alpha", 1);
        tokenData.SetValue("beta", 2);
        tokenData.SetValue("gamma", 3);

        // Act
        var keys = tokenData.Keys.ToList();

        // Assert
        keys.Should().HaveCount(3);
        keys.Should().Contain(new[] { "alpha", "beta", "gamma" });
    }
}
