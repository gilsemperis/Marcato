using FluentAssertions;
using VibeWorkflow.PetriNet;
using Xunit;

namespace VibeWorkflow.WorkflowNet.Tests;

// Sample activities for testing
public class ValidateData : Activity
{
    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "Validating data");
        var result = CopyData(incomingToken);
        result.SetValue("validated", true);
        return result;
    }
}

public class ProcessRequest : Activity
{
    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "Processing request");
        var result = CopyData(incomingToken);
        result.SetValue("processed", true);
        return result;
    }
}

public class SendNotification : Activity
{
    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "Sending notification");
        var result = CopyData(incomingToken);
        result.SetValue("notified", true);
        return result;
    }
}

public class WaitForApproval : Activity
{
    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "Waiting for approval");
        var result = CopyData(incomingToken);
        result.SetValue("approved", true);
        return result;
    }
}

public class ReserveResource : Activity
{
    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "Reserving resource");
        var result = CopyData(incomingToken);
        result.SetValue("reserved", true);
        return result;
    }
}

public class AllocateInventory : Activity
{
    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "Allocating inventory");
        var result = CopyData(incomingToken);
        result.SetValue("allocated", true);
        return result;
    }
}

public class NotifyWarehouse : Activity
{
    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "Notifying warehouse");
        var result = CopyData(incomingToken);
        result.SetValue("warehouse_notified", true);
        return result;
    }
}

public class ShipOrder : Activity
{
    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "Shipping order");
        var result = CopyData(incomingToken);
        result.SetValue("shipped", true);
        return result;
    }
}

public class UpdateMetrics : Activity
{
    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "Updating metrics");
        var result = CopyData(incomingToken);
        result.SetValue("metrics_updated", true);
        return result;
    }
}

public class RetryOperation : Activity
{
    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "Retrying operation");
        var result = CopyData(incomingToken);
        result.SetValue("retried", true);
        return result;
    }
}

public class ActivityWorkflowBuilderTests
{
    [Fact]
    public void ActivityBuilder_Should_CreateSimpleSequentialWorkflow()
    {
        var workflow = new ActivityWorkflowBuilder("simple-sequence")
            .Start()
            .Activity(new ValidateData())
            .Activity(new ProcessRequest())
            .Activity(new SendNotification())
            .End()
            .Build();

        workflow.Name.Should().Be("simple-sequence");
        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.Places.Should().HaveCount(5);
        workflow.Transitions.Should().HaveCount(4);
    }

    [Fact]
    public void ActivityBuilder_Should_WorkWithoutExplicitStartAndEnd()
    {
        var workflow = new ActivityWorkflowBuilder("implicit-bookends")
            .Activity(new ValidateData())
            .Activity(new ProcessRequest())
            .Activity(new SendNotification())
            .Build();

        workflow.Name.Should().Be("implicit-bookends");
        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.SourcePlace.Should().NotBeNull();
        workflow.SinkPlace.Should().NotBeNull();
        workflow.Places.Should().HaveCount(5);
        workflow.Transitions.Should().HaveCount(4);
    }

    [Fact]
    public void ActivityBuilder_Should_CreateWorkflowWithManualActivity()
    {
        var workflow = new ActivityWorkflowBuilder("manual-approval")
            .Start()
            .Activity(new ProcessRequest())
            .ManualActivity(new WaitForApproval(), "manager")
            .Activity(new SendNotification())
            .End()
            .Build();

        workflow.IsWorkflowNet().Should().BeTrue();
        var manualTransition = workflow.Transitions.OfType<ManualTransition>().Single();
        manualTransition.RequiredRole.Should().Be("manager");
    }

    [Fact]
    public void ActivityBuilder_Should_CreateWorkflowWithTimedActivity()
    {
        var workflow = new ActivityWorkflowBuilder("timed-retry")
            .Start()
            .Activity(new ProcessRequest())
            .TimedActivity(new RetryOperation(), TimeSpan.FromSeconds(30))
            .Activity(new SendNotification())
            .End()
            .Build();

        workflow.IsWorkflowNet().Should().BeTrue();
        var timedTransition = workflow.Transitions.OfType<TimedTransition>().Single();
        timedTransition.Delay.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void ActivityBuilder_Should_CreateWorkflowWithMessageActivity()
    {
        var workflow = new ActivityWorkflowBuilder("event-driven")
            .Start()
            .Activity(new ProcessRequest())
            .MessageActivity(new WaitForApproval(), "ApprovalResponse", "requestId")
            .Activity(new SendNotification())
            .End()
            .Build();

        workflow.IsWorkflowNet().Should().BeTrue();
        var messageTransition = workflow.Transitions.OfType<MessageTransition>().Single();
        messageTransition.MessageType.Should().Be("ApprovalResponse");
        messageTransition.CorrelationKey.Should().Be("requestId");
    }

    [Fact]
    public void ActivityBuilder_Should_CreateWorkflowWithConditionalDecision()
    {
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

        workflow.IsWorkflowNet().Should().BeTrue();
    }

    [Fact]
    public void ActivityBuilder_Should_CreateWorkflowWithParallelFork()
    {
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

        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.Transitions.Should().HaveCount(8);
    }

    [Fact]
    public void ActivityBuilder_Should_CreateWorkflowWithNestedDecisions()
    {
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
                .Else(typeB => typeB.Activity(new UpdateMetrics()))
            )
            .End()
            .Build();

        workflow.IsWorkflowNet().Should().BeTrue();
    }

    [Fact]
    public void ActivityBuilder_Should_HandleComplexOrderFulfillmentWorkflow()
    {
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

        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.Places.Should().NotBeEmpty();
        workflow.Transitions.Should().NotBeEmpty();
    }

    [Fact]
    public void ActivityBuilder_Should_AllowCustomStartAndEndActivities()
    {
        var customStart = new ValidateData();
        var customEnd = new SendNotification();

        var workflow = new ActivityWorkflowBuilder("custom-bookends")
            .WithStartActivity(customStart)
            .Activity(new ProcessRequest())
            .WithEndActivity(customEnd)
            .Build();

        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.SourcePlace.Should().NotBeNull();
        workflow.SinkPlace.Should().NotBeNull();
        workflow.Transitions.Count.Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public void ActivityBuilder_Should_AutomaticallyAddEnd()
    {
        var builder = new ActivityWorkflowBuilder("auto-end")
            .Start()
            .Activity(new ValidateData());

        var workflow = builder.Build();

        workflow.SinkPlace.Should().NotBeNull();
        workflow.Places.OfType<SinkPlace>().Should().HaveCount(1);
        workflow.IsWorkflowNet().Should().BeTrue();
    }

    [Fact]
    public void ActivityBuilder_Should_CreateWorkflowWithMixedActivityTypes()
    {
        var workflow = new ActivityWorkflowBuilder("mixed-activities")
            .Start()
            .Activity(new ValidateData())
            .ManualActivity(new WaitForApproval(), "supervisor")
            .Fork(fork => fork
                .Branch(b => b.TimedActivity(new RetryOperation(), TimeSpan.FromSeconds(10)))
                .Branch(b => b.Activity(new ProcessRequest()))
            )
            .MessageActivity(new SendNotification(), "NotificationAck", "orderId")
            .End()
            .Build();

        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.Transitions.OfType<AutomaticTransition>().Should().NotBeEmpty();
        workflow.Transitions.OfType<ManualTransition>().Should().NotBeEmpty();
        workflow.Transitions.OfType<TimedTransition>().Should().NotBeEmpty();
        workflow.Transitions.OfType<MessageTransition>().Should().NotBeEmpty();
    }

    [Fact]
    public void ActivityBuilder_Should_BuildAndValidateValidWorkflow()
    {
        var workflow = new ActivityWorkflowBuilder("valid-workflow")
            .Start()
            .Activity(new ValidateData())
            .Activity(new ProcessRequest())
            .End()
            .BuildAndValidate();

        workflow.IsWorkflowNet().Should().BeTrue();
    }

    [Fact]
    public void ActivityBuilder_Should_ThrowOnBuildAndValidateInvalidWorkflow()
    {
        var builder = new ActivityWorkflowBuilder("invalid-workflow")
            .Start()
            .Activity(new ValidateData());

        builder.Invoking(b => b.BuildAndValidate())
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void ActivityBuilder_Should_CreateWorkflowWithMultipleBranches()
    {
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

        workflow.IsWorkflowNet().Should().BeTrue();
    }

    [Fact]
    public void ActivityBuilder_Should_HandleLongSequence()
    {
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

        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.Transitions.Should().HaveCount(9);
        workflow.Places.Should().HaveCount(10);
    }

    [Fact]
    public void ActivityBuilder_Should_SupportOptionalStart()
    {
        var workflow = new ActivityWorkflowBuilder("with-start")
            .Start()
            .Activity(new ValidateData())
            .Activity(new ProcessRequest())
            .Build();

        workflow.Name.Should().Be("with-start");
        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.SourcePlace.Should().NotBeNull();
        workflow.SinkPlace.Should().NotBeNull();
    }

    [Fact]
    public void ActivityBuilder_Should_SupportOptionalEnd()
    {
        var workflow = new ActivityWorkflowBuilder("with-end")
            .Activity(new ValidateData())
            .Activity(new ProcessRequest())
            .End()
            .Build();

        workflow.Name.Should().Be("with-end");
        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.SourcePlace.Should().NotBeNull();
        workflow.SinkPlace.Should().NotBeNull();
    }

    [Fact]
    public void ActivityBuilder_Should_SupportBothStartAndEnd()
    {
        var workflow = new ActivityWorkflowBuilder("with-both")
            .Start()
            .Activity(new ValidateData())
            .Activity(new ProcessRequest())
            .End()
            .Build();

        workflow.Name.Should().Be("with-both");
        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.SourcePlace.Should().NotBeNull();
        workflow.SinkPlace.Should().NotBeNull();
    }
}
