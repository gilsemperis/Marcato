using FluentAssertions;
using VibeWorkflow.PetriNet;
using Xunit;

namespace VibeWorkflow.WorkflowNet.Tests;

// Sample activities for testing
public class ValidateData : Activity 
{ 
    public override async Task<TokenData> Execute()
    {
        Log("Validating data");
        var data = GetIncomingToken().Data;
        var result = new TokenData();
        foreach (var key in data.Keys)
            result.SetValue(key, data[key]);
        result.SetValue("validated", true);
        return result;
    }
}

public class ProcessRequest : Activity 
{ 
    public override async Task<TokenData> Execute()
    {
        Log("Processing request");
        var data = GetIncomingToken().Data;
        var result = new TokenData();
        foreach (var key in data.Keys)
            result.SetValue(key, data[key]);
        result.SetValue("processed", true);
        return result;
    }
}

public class SendNotification : Activity 
{ 
    public override async Task<TokenData> Execute()
    {
        Log("Sending notification");
        var data = GetIncomingToken().Data;
        var result = new TokenData();
        foreach (var key in data.Keys)
            result.SetValue(key, data[key]);
        result.SetValue("notified", true);
        return result;
    }
}

public class WaitForApproval : Activity 
{ 
    public override async Task<TokenData> Execute()
    {
        Log("Waiting for approval");
        var data = GetIncomingToken().Data;
        var result = new TokenData();
        foreach (var key in data.Keys)
            result.SetValue(key, data[key]);
        result.SetValue("approved", true);
        return result;
    }
}

public class ReserveResource : Activity 
{ 
    public override async Task<TokenData> Execute()
    {
        Log("Reserving resource");
        var data = GetIncomingToken().Data;
        var result = new TokenData();
        foreach (var key in data.Keys)
            result.SetValue(key, data[key]);
        result.SetValue("reserved", true);
        return result;
    }
}

public class AllocateInventory : Activity 
{ 
    public override async Task<TokenData> Execute()
    {
        Log("Allocating inventory");
        var data = GetIncomingToken().Data;
        var result = new TokenData();
        foreach (var key in data.Keys)
            result.SetValue(key, data[key]);
        result.SetValue("allocated", true);
        return result;
    }
}

public class NotifyWarehouse : Activity 
{ 
    public override async Task<TokenData> Execute()
    {
        Log("Notifying warehouse");
        var data = GetIncomingToken().Data;
        var result = new TokenData();
        foreach (var key in data.Keys)
            result.SetValue(key, data[key]);
        result.SetValue("warehouse_notified", true);
        return result;
    }
}

public class ShipOrder : Activity 
{ 
    public override async Task<TokenData> Execute()
    {
        Log("Shipping order");
        var data = GetIncomingToken().Data;
        var result = new TokenData();
        foreach (var key in data.Keys)
            result.SetValue(key, data[key]);
        result.SetValue("shipped", true);
        return result;
    }
}

public class UpdateMetrics : Activity 
{ 
    public override async Task<TokenData> Execute()
    {
        Log("Updating metrics");
        var data = GetIncomingToken().Data;
        var result = new TokenData();
        foreach (var key in data.Keys)
            result.SetValue(key, data[key]);
        result.SetValue("metrics_updated", true);
        return result;
    }
}

public class RetryOperation : Activity 
{ 
    public override async Task<TokenData> Execute()
    {
        Log("Retrying operation");
        var data = GetIncomingToken().Data;
        var result = new TokenData();
        foreach (var key in data.Keys)
            result.SetValue(key, data[key]);
        result.SetValue("retried", true);
        return result;
    }
}

public class ActivityWorkflowBuilderTests
{
    [Fact]
    public void ActivityBuilder_Should_CreateSimpleSequentialWorkflow()
    {
        // Arrange & Act
        var workflow = new ActivityWorkflowBuilder("simple-sequence")
            .Start()
            .Activity(new ValidateData())
            .Activity(new ProcessRequest())
            .Activity(new SendNotification())
            .End()
            .Build();

        // Assert
        workflow.Name.Should().Be("simple-sequence");
        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.Places.Should().HaveCount(5); // start, 3 intermediate, end
        workflow.Transitions.Should().HaveCount(4); // 3 activities + 1 end wrapper
    }

    [Fact]
    public void ActivityBuilder_Should_WorkWithoutExplicitStartAndEnd()
    {
        // Arrange & Act - new style without Start()/End() boilerplate
        var workflow = new ActivityWorkflowBuilder("implicit-bookends")
            .Activity(new ValidateData())
            .Activity(new ProcessRequest())
            .Activity(new SendNotification())
            .Build();

        // Assert - Start and End should be added automatically
        workflow.Name.Should().Be("implicit-bookends");
        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.SourcePlace.Should().NotBeNull();
        workflow.SinkPlace.Should().NotBeNull();
        workflow.Places.Should().HaveCount(5); // start, 3 intermediate, end
        workflow.Transitions.Should().HaveCount(4); // 3 activities + 1 end wrapper
    }

    [Fact]
    public void ActivityBuilder_Should_CreateWorkflowWithManualActivity()
    {
        // Arrange & Act
        var workflow = new ActivityWorkflowBuilder("manual-approval")
            .Start()
            .Activity(new ProcessRequest())
            .ManualActivity(new WaitForApproval(), "manager")
            .Activity(new SendNotification())
            .End()
            .Build();

        // Assert
        workflow.IsWorkflowNet().Should().BeTrue();
        var manualTransition = workflow.Transitions.OfType<ManualTransition>().Single();
        manualTransition.RequiredRole.Should().Be("manager");
    }

    [Fact]
    public void ActivityBuilder_Should_CreateWorkflowWithTimedActivity()
    {
        // Arrange & Act
        var workflow = new ActivityWorkflowBuilder("timed-retry")
            .Start()
            .Activity(new ProcessRequest())
            .TimedActivity(new RetryOperation(), TimeSpan.FromSeconds(30))
            .Activity(new SendNotification())
            .End()
            .Build();

        // Assert
        workflow.IsWorkflowNet().Should().BeTrue();
        var timedTransition = workflow.Transitions.OfType<TimedTransition>().Single();
        timedTransition.Delay.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void ActivityBuilder_Should_CreateWorkflowWithMessageActivity()
    {
        // Arrange & Act
        var workflow = new ActivityWorkflowBuilder("event-driven")
            .Start()
            .Activity(new ProcessRequest())
            .MessageActivity(new WaitForApproval(), "ApprovalResponse", "requestId")
            .Activity(new SendNotification())
            .End()
            .Build();

        // Assert
        workflow.IsWorkflowNet().Should().BeTrue();
        var messageTransition = workflow.Transitions.OfType<MessageTransition>().Single();
        messageTransition.MessageType.Should().Be("ApprovalResponse");
        messageTransition.CorrelationKey.Should().Be("requestId");
    }

    [Fact]
    public void ActivityBuilder_Should_CreateWorkflowWithConditionalDecision()
    {
        // Arrange & Act
        var workflow = new ActivityWorkflowBuilder("conditional-workflow")
            .Start()
            .Activity(new ValidateData())
            .Decision("is-valid", decision => decision
                .Then(ctx => ctx.TryGetValue("isValid", out object? val) && val is bool b && b, 
                    then => then.Activity(new ProcessRequest()))
                .Else(els => els.Activity(new SendNotification()))
            )
            .End()
            .Build();

        // Assert
        workflow.IsWorkflowNet().Should().BeTrue();
        // Should have branches for both conditions
        var arcsFromValidate = workflow.Arcs
            .Where(a => a.Source.Id.Contains("Validate"));
    }

    [Fact]
    public void ActivityBuilder_Should_CreateWorkflowWithParallelFork()
    {
        // Arrange & Act
        var workflow = new ActivityWorkflowBuilder("parallel-processing")
            .Start()
            .Activity(new ValidateData())
            .Fork(fork => fork
                .Branch(b => b.Activity(new ReserveResource()))
                .Branch(b => b.Activity(new AllocateInventory()))
                .Branch(b => b.Activity(new NotifyWarehouse()))
            )
            .Activity(new ShipOrder())
            .End()
            .Build();

        // Assert
        workflow.IsWorkflowNet().Should().BeTrue();
        // Verify parallel structure - should have transitions for fork and join
        workflow.Transitions.Should().HaveCount(8); // validate, fork, 3 parallel, join, ship, end
    }

    [Fact]
    public void ActivityBuilder_Should_CreateWorkflowWithNestedDecisions()
    {
        // Arrange & Act
        var workflow = new ActivityWorkflowBuilder("nested-decisions")
            .Start()
            .Activity(new ValidateData())
            .Decision("outer-check", outer => outer
                .Then(ctx => ctx.TryGetValue("type", out object? val) && val is string s && s == "A",
                    thenA => thenA
                        .Activity(new ProcessRequest())
                        .Decision("inner-check-a", inner => inner
                            .Then(ctx => ctx.TryGetValue("priority", out object? p) && p is int && (int)p > 5,
                                high => high.Activity(new SendNotification())
                            )
                            .Else(low => low.Activity(new UpdateMetrics()))
                        )
                )
                .Else(typeB => typeB
                    .Activity(new UpdateMetrics())
                )
            )
            .End()
            .Build();

        // Assert
        workflow.IsWorkflowNet().Should().BeTrue();
    }

    [Fact]
    public void ActivityBuilder_Should_HandleComplexOrderFulfillmentWorkflow()
    {
        // Arrange & Act
        var workflow = new ActivityWorkflowBuilder("order-fulfillment")
            .Start()
            .Activity(new ValidateData())
            .Decision("is-valid", decision => decision
                .Then(ctx => ctx.TryGetValue("valid", out object? v) && v is bool valid && valid,
                    valid => valid
                        .Fork(fork => fork
                            .Branch(b => b.Activity(new ProcessRequest()))
                            .Branch(b => b.Activity(new ReserveResource()))
                            .Branch(b => b.Activity(new AllocateInventory()))
                        )
                        .Activity(new ShipOrder())
                )
                .Else(els => els.Activity(new SendNotification()))
            )
            .End()
            .Build();

        // Assert
        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.Places.Should().NotBeEmpty();
        workflow.Transitions.Should().NotBeEmpty();
    }

    [Fact]
    public void ActivityBuilder_Should_AllowCustomStartAndEndActivities()
    {
        // Arrange & Act
        var customStart = new ValidateData();
        var customEnd = new SendNotification();
        
        var workflow = new ActivityWorkflowBuilder("custom-bookends")
            .WithStartActivity(customStart)
            .Activity(new ProcessRequest())
            .WithEndActivity(customEnd)
            .Build();

        // Assert - custom activities should be registered
        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.SourcePlace.Should().NotBeNull();
        workflow.SinkPlace.Should().NotBeNull();
        // Workflow should contain transitions for ProcessRequest plus end (start doesn't create a transition in basic flow)
        workflow.Transitions.Count.Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public void ActivityBuilder_Should_AutomaticallyAddEnd()
    {
        // Arrange
        var builder = new ActivityWorkflowBuilder("auto-end")
            .Start()
            .Activity(new ValidateData());
        // Intentionally not calling End()

        // Act
        var workflow = builder.Build();

        // Assert - Build() should automatically add sink
        workflow.SinkPlace.Should().NotBeNull();
        workflow.Places.OfType<SinkPlace>().Should().HaveCount(1);
        workflow.IsWorkflowNet().Should().BeTrue();
    }

    [Fact]
    public void ActivityBuilder_Should_CreateWorkflowWithMixedActivityTypes()
    {
        // Arrange & Act
        var workflow = new ActivityWorkflowBuilder("mixed-activities")
            .Start()
            .Activity(new ValidateData()) // automatic
            .ManualActivity(new WaitForApproval(), "supervisor")
            .Fork(fork => fork
                .Branch(b => b.TimedActivity(new RetryOperation(), TimeSpan.FromSeconds(10)))
                .Branch(b => b.Activity(new ProcessRequest()))
            )
            .MessageActivity(new SendNotification(), "NotificationAck", "orderId")
            .End()
            .Build();

        // Assert
        workflow.IsWorkflowNet().Should().BeTrue(); // Valid workflow net with proper fork/join structure
        workflow.Transitions.OfType<AutomaticTransition>().Should().NotBeEmpty();
        workflow.Transitions.OfType<ManualTransition>().Should().NotBeEmpty();
        workflow.Transitions.OfType<TimedTransition>().Should().NotBeEmpty();
        workflow.Transitions.OfType<MessageTransition>().Should().NotBeEmpty();
    }

    [Fact]
    public void ActivityBuilder_Should_BuildAndValidateValidWorkflow()
    {
        // Arrange & Act
        var workflow = new ActivityWorkflowBuilder("valid-workflow")
            .Start()
            .Activity(new ValidateData())
            .Activity(new ProcessRequest())
            .End()
            .BuildAndValidate();

        // Assert
        workflow.IsWorkflowNet().Should().BeTrue();
    }

    [Fact]
    public void ActivityBuilder_Should_ThrowOnBuildAndValidateInvalidWorkflow()
    {
        // Arrange
        var builder = new ActivityWorkflowBuilder("invalid-workflow")
            .Start()
            .Activity(new ValidateData())
            // End() not called, so not a valid WF-net
            ;

        // Act & Assert
        builder.Invoking(b => b.BuildAndValidate())
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void ActivityBuilder_Should_CreateWorkflowWithMultipleBranches()
    {
        // Arrange & Act
        var workflow = new ActivityWorkflowBuilder("multi-branch")
            .Start()
            .Decision("route-type", decision => decision
                .Then(ctx => ctx.TryGetValue("type", out object? t) && t is string s && s == "urgent",
                    urgent => urgent
                        .Activity(new ProcessRequest())
                        .Activity(new SendNotification())
                )
                .Then(ctx => ctx.TryGetValue("type", out object? t) && t is string s && s == "normal",
                    normal => normal
                        .Activity(new ValidateData())
                        .Activity(new ProcessRequest())
                )
                .Else(els => els.Activity(new UpdateMetrics()))
            )
            .End()
            .Build();

        // Assert
        workflow.IsWorkflowNet().Should().BeTrue();
    }

    [Fact]
    public void ActivityBuilder_Should_HandleLongSequence()
    {
        // Arrange & Act
        var workflow = new ActivityWorkflowBuilder("long-sequence")
            .Start()
            .Activity(new ValidateData())
            .Activity(new ProcessRequest())
            .Activity(new ReserveResource())
            .Activity(new AllocateInventory())
            .Activity(new NotifyWarehouse())
            .Activity(new ShipOrder())
            .Activity(new SendNotification())
            .Activity(new UpdateMetrics())
            .End()
            .Build();

        // Assert
        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.Transitions.Should().HaveCount(9); // 8 activities + 1 end wrapper
        workflow.Places.Should().HaveCount(10); // start + 8 intermediate + end
    }

    [Fact]
    public void ActivityBuilder_Should_SupportOptionalStart()
    {
        // Arrange & Act - using optional Start() method
        var workflow = new ActivityWorkflowBuilder("with-start")
            .Start()
            .Activity(new ValidateData())
            .Activity(new ProcessRequest())
            .Build();

        // Assert
        workflow.Name.Should().Be("with-start");
        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.SourcePlace.Should().NotBeNull();
        workflow.SinkPlace.Should().NotBeNull();
    }

    [Fact]
    public void ActivityBuilder_Should_SupportOptionalEnd()
    {
        // Arrange & Act - using optional End() method
        var workflow = new ActivityWorkflowBuilder("with-end")
            .Activity(new ValidateData())
            .Activity(new ProcessRequest())
            .End()
            .Build();

        // Assert
        workflow.Name.Should().Be("with-end");
        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.SourcePlace.Should().NotBeNull();
        workflow.SinkPlace.Should().NotBeNull();
    }

    [Fact]
    public void ActivityBuilder_Should_SupportBothStartAndEnd()
    {
        // Arrange & Act - using both optional Start() and End() methods
        var workflow = new ActivityWorkflowBuilder("with-both")
            .Start()
            .Activity(new ValidateData())
            .Activity(new ProcessRequest())
            .End()
            .Build();

        // Assert
        workflow.Name.Should().Be("with-both");
        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.SourcePlace.Should().NotBeNull();
        workflow.SinkPlace.Should().NotBeNull();
    }
}
