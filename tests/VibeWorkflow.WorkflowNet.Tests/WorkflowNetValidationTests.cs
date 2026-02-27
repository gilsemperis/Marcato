using FluentAssertions;
using VibeWorkflow.PetriNet;
using Xunit;

namespace VibeWorkflow.WorkflowNet.Tests;

public class WorkflowNetValidationTests
{
    [Fact]
    public void ValidWorkflowNet_Should_PassValidation()
    {
        // Arrange
        var net = new WorkflowNet { Name = "ValidWFNet" };
        var source = net.AddPlace<SourcePlace>("start", initialTokens: 1);
        var p1 = net.AddPlace<NormalPlace>("p1");
        var sink = net.AddPlace<SinkPlace>("end");
        var t1 = net.AddTransition<AutomaticTransition>("t1");
        var t2 = net.AddTransition<AutomaticTransition>("t2");

        net.AddArc<NormalArc>(source, t1);
        net.AddArc<NormalArc>(t1, p1);
        net.AddArc<NormalArc>(p1, t2);
        net.AddArc<NormalArc>(t2, sink);

        // Act
        var result = net.ValidateWorkflowNet();

        // Assert
        result.IsValid.Should().BeTrue();
        result.Issues.Should().BeEmpty();
        net.IsWorkflowNet().Should().BeTrue();
    }

    [Fact]
    public void WorkflowNet_WithMultipleSources_Should_FailValidation()
    {
        // Arrange
        var net = new WorkflowNet();
        net.AddPlace<SourcePlace>("start1");
        net.AddPlace<SourcePlace>("start2");
        net.AddPlace<SinkPlace>("end");

        // Act
        var result = net.ValidateWorkflowNet();

        // Assert
        result.IsValid.Should().BeFalse();
        result.Issues.Should().Contain(issue => issue.Contains("one SourcePlace"));
    }

    [Fact]
    public void WorkflowNet_WithMultipleSinks_Should_FailValidation()
    {
        // Arrange
        var net = new WorkflowNet();
        net.AddPlace<SourcePlace>("start");
        net.AddPlace<SinkPlace>("end1");
        net.AddPlace<SinkPlace>("end2");

        // Act
        var result = net.ValidateWorkflowNet();

        // Assert
        result.IsValid.Should().BeFalse();
        result.Issues.Should().Contain(issue => issue.Contains("one SinkPlace"));
    }

    [Fact]
    public void WorkflowNet_WithSourceIncomingArc_Should_FailValidation()
    {
        // Arrange
        var net = new WorkflowNet();
        var source = net.AddPlace<SourcePlace>("start");
        var p1 = net.AddPlace<NormalPlace>("p1");
        var sink = net.AddPlace<SinkPlace>("end");
        var t1 = net.AddTransition<AutomaticTransition>("t1");

        net.AddArc<NormalArc>(p1, t1);
        net.AddArc<NormalArc>(t1, source); // Incoming arc to source
        net.AddArc<NormalArc>(t1, sink);

        // Act
        var result = net.ValidateWorkflowNet();

        // Assert
        result.IsValid.Should().BeFalse();
        result.Issues.Should().Contain(issue => issue.Contains("SourcePlace") && issue.Contains("incoming"));
    }

    [Fact]
    public void WorkflowNet_WithSinkOutgoingArc_Should_FailValidation()
    {
        // Arrange
        var net = new WorkflowNet();
        var source = net.AddPlace<SourcePlace>("start");
        var sink = net.AddPlace<SinkPlace>("end");
        var p1 = net.AddPlace<NormalPlace>("p1");
        var t1 = net.AddTransition<AutomaticTransition>("t1");
        var t2 = net.AddTransition<AutomaticTransition>("t2");

        net.AddArc<NormalArc>(source, t1);
        net.AddArc<NormalArc>(t1, sink);
        net.AddArc<NormalArc>(sink, t2); // Outgoing arc from sink
        net.AddArc<NormalArc>(t2, p1);

        // Act
        var result = net.ValidateWorkflowNet();

        // Assert
        result.IsValid.Should().BeFalse();
        result.Issues.Should().Contain(issue => issue.Contains("SinkPlace") && issue.Contains("outgoing"));
    }

    [Fact]
    public void WorkflowNet_WithNodeNotOnPath_Should_FailValidation()
    {
        // Arrange
        var net = new WorkflowNet();
        var source = net.AddPlace<SourcePlace>("start", initialTokens: 1);
        var sink = net.AddPlace<SinkPlace>("end");
        var p1 = net.AddPlace<NormalPlace>("p1");
        var t1 = net.AddTransition<AutomaticTransition>("t1");
        var t2 = net.AddTransition<AutomaticTransition>("t2");

        // Disconnected subgraph
        var orphanStart = net.AddPlace<NormalPlace>("orphan-start");
        var orphanEnd = net.AddPlace<NormalPlace>("orphan-end");
        var orphanTransition = net.AddTransition<AutomaticTransition>("orphan-t");

        net.AddArc<NormalArc>(source, t1);
        net.AddArc<NormalArc>(t1, p1);
        net.AddArc<NormalArc>(p1, t2);
        net.AddArc<NormalArc>(t2, sink);

        net.AddArc<NormalArc>(orphanStart, orphanTransition);
        net.AddArc<NormalArc>(orphanTransition, orphanEnd);

        // Act
        var result = net.ValidateWorkflowNet();

        // Assert
        result.IsValid.Should().BeFalse();
        result.Issues.Should().Contain(issue => issue.Contains("orphan"));
    }
}
