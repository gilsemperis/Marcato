using FluentAssertions;
using VibeWorkflow.PetriNet;
using Xunit;

namespace VibeWorkflow.WorkflowNet.Tests;

public class WorkflowBuilderTests
{
    [Fact]
    public void FluentBuilder_Should_CreateSimpleSequentialWorkflow()
    {
        // Arrange & Act
        var workflow = new WorkflowBuilder("simple-workflow")
            .AddSourcePlace("start")
            .AddPlace("processing")
            .AddSinkPlace("end")
            .AddTransition("step1")
            .AddTransition("step2")
            .AddArc("start", "step1")
            .AddArc("step1", "processing")
            .AddArc("processing", "step2")
            .AddArc("step2", "end")
            .Build();

        // Assert
        workflow.Name.Should().Be("simple-workflow");
        workflow.Places.Should().HaveCount(3);
        workflow.Transitions.Should().HaveCount(2);
        workflow.Arcs.Should().HaveCount(4);
        workflow.IsWorkflowNet().Should().BeTrue();
    }

    [Fact]
    public void FluentBuilder_Should_CreateParallelWorkflow()
    {
        // Arrange & Act
        var workflow = new WorkflowBuilder("parallel-workflow")
            .AddSourcePlace("start")
            .AddPlace("branch-a")
            .AddPlace("branch-b")
            .AddPlace("done-a")
            .AddPlace("done-b")
            .AddSinkPlace("end")
            .AddTransition("split")
            .AddTransition("task-a")
            .AddTransition("task-b")
            .AddTransition("join")
            // Split into two branches
            .AddArc("start", "split")
            .AddArc("split", "branch-a")
            .AddArc("split", "branch-b")
            // Process branches
            .AddArc("branch-a", "task-a")
            .AddArc("task-a", "done-a")
            .AddArc("branch-b", "task-b")
            .AddArc("task-b", "done-b")
            // Join back
            .AddArc("done-a", "join")
            .AddArc("done-b", "join")
            .AddArc("join", "end")
            .Build();

        // Assert
        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.Transitions.Should().HaveCount(4);
        
        // Verify split creates two outputs
        var splitTransition = workflow.GetTransition("split");
        splitTransition.OutgoingArcs.Should().HaveCount(2);
        
        // Verify join waits for two inputs
        var joinTransition = workflow.GetTransition("join");
        joinTransition.IncomingArcs.Should().HaveCount(2);
    }

    [Fact]
    public void FluentBuilder_Should_CreateWorkflowWithConditionalRouting()
    {
        // Arrange & Act
        var workflow = new WorkflowBuilder("conditional-workflow")
            .AddSourcePlace("start")
            .AddPlace("validated")
            .AddPlace("approved")
            .AddPlace("rejected")
            .AddSinkPlace("success")
            .AddSinkPlace("failure")
            .AddTransition("validate")
            .AddTransition("approve-handler")
            .AddTransition("reject-handler")
            // Validation step
            .AddArc("start", "validate")
            .AddArc("validate", "validated")
            // Conditional routing based on validation result
            .AddArc("validated", "approve-handler", ctx => 
                ctx.TryGetValue("isValid", out object? valid) && valid is bool b && b)
            .AddArc("validated", "reject-handler", ctx => 
                ctx.TryGetValue("isValid", out object? valid) && valid is bool b && !b)
            // Final destinations
            .AddArc("approve-handler", "success")
            .AddArc("reject-handler", "failure")
            .Build();

        // Assert
        workflow.IsWorkflowNet().Should().BeFalse(); // Multiple sinks
        workflow.Places.OfType<SinkPlace>().Should().HaveCount(2);
        
        // Verify conditional arcs have guards
        var conditionalArcs = workflow.Arcs
            .Where(a => a.Source.Id == "validated")
            .ToList();
        conditionalArcs.Should().HaveCount(2);
        conditionalArcs.Should().OnlyContain(arc => arc.Guard != null);
    }

    [Fact]
    public void FluentBuilder_Should_CreateWorkflowWithTimedTransition()
    {
        // Arrange & Act
        var workflow = new WorkflowBuilder("timed-workflow")
            .AddSourcePlace("start")
            .AddPlace("waiting")
            .AddSinkPlace("end")
            .AddTimedTransition("delay-5-seconds", TimeSpan.FromSeconds(5))
            .AddTransition("complete")
            .AddArc("start", "delay-5-seconds")
            .AddArc("delay-5-seconds", "waiting")
            .AddArc("waiting", "complete")
            .AddArc("complete", "end")
            .Build();

        // Assert
        workflow.IsWorkflowNet().Should().BeTrue();
        var timedTransition = workflow.GetTransition("delay-5-seconds") as TimedTransition;
        timedTransition.Should().NotBeNull();
        timedTransition!.Delay.Should().Be(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void FluentBuilder_Should_CreateWorkflowWithManualTransition()
    {
        // Arrange & Act
        var workflow = new WorkflowBuilder("manual-approval-workflow")
            .AddSourcePlace("start")
            .AddPlace("pending-approval")
            .AddSinkPlace("end")
            .AddTransition("submit")
            .AddManualTransition("manager-approval", "manager")
            .AddArc("start", "submit")
            .AddArc("submit", "pending-approval")
            .AddArc("pending-approval", "manager-approval")
            .AddArc("manager-approval", "end")
            .Build();

        // Assert
        workflow.IsWorkflowNet().Should().BeTrue();
        var manualTransition = workflow.GetTransition("manager-approval") as ManualTransition;
        manualTransition.Should().NotBeNull();
        manualTransition!.RequiredRole.Should().Be("manager");
    }

    [Fact]
    public void FluentBuilder_Should_CreateWorkflowWithMessageTransition()
    {
        // Arrange & Act
        var workflow = new WorkflowBuilder("message-workflow")
            .AddSourcePlace("start")
            .AddPlace("awaiting-response")
            .AddSinkPlace("end")
            .AddTransition("send-request")
            .AddMessageTransition("receive-response", "ApiResponse", "requestId")
            .AddArc("start", "send-request")
            .AddArc("send-request", "awaiting-response")
            .AddArc("awaiting-response", "receive-response")
            .AddArc("receive-response", "end")
            .Build();

        // Assert
        workflow.IsWorkflowNet().Should().BeTrue();
        var messageTransition = workflow.GetTransition("receive-response") as MessageTransition;
        messageTransition.Should().NotBeNull();
        messageTransition!.MessageType.Should().Be("ApiResponse");
        messageTransition.CorrelationKey.Should().Be("requestId");
    }

    [Fact]
    public void FluentBuilder_Should_CreateWorkflowWithInhibitorArc()
    {
        // Arrange & Act
        var workflow = new WorkflowBuilder("inhibitor-workflow")
            .AddSourcePlace("start")
            .AddPlace("process")
            .AddPlace("lock")
            .AddSinkPlace("end")
            .AddTransition("begin")
            .AddTransition("execute") // Only fires when lock has 0 tokens
            .AddArc("start", "begin")
            .AddArc("begin", "process")
            .AddInhibitorArc("lock", "execute", threshold: 0)
            .AddArc("process", "execute")
            .AddArc("execute", "end")
            .Build();

        // Assert
        workflow.IsWorkflowNet().Should().BeFalse(); // lock place not on path
        var inhibitorArc = workflow.Arcs.OfType<InhibitorArc>().Single();
        inhibitorArc.InhibitorThreshold.Should().Be(0);
    }

    [Fact]
    public void FluentBuilder_Should_CreateWorkflowWithReadArc()
    {
        // Arrange & Act
        var workflow = new WorkflowBuilder("read-arc-workflow")
            .AddSourcePlace("start")
            .AddPlace("resource")
            .AddSinkPlace("end")
            .AddTransition("init")
            .AddTransition("read-resource") // Reads without consuming
            .AddArc("start", "init")
            .AddArc("init", "resource")
            .AddReadArc("resource", "read-resource", createCopy: true)
            .AddArc("read-resource", "end")
            .Build();

        // Assert
        var readArc = workflow.Arcs.OfType<ReadArc>().Single();
        readArc.CreateCopy.Should().BeTrue();
    }

    [Fact]
    public void FluentBuilder_Should_CreateWorkflowWithResetArc()
    {
        // Arrange & Act
        var workflow = new WorkflowBuilder("reset-arc-workflow")
            .AddSourcePlace("start")
            .AddPlace("buffer")
            .AddSinkPlace("end")
            .AddTransition("fill-buffer")
            .AddTransition("clear-buffer")
            .AddArc("start", "fill-buffer")
            .AddArc("fill-buffer", "buffer")
            .AddResetArc("buffer", "clear-buffer", preserveTokenData: true)
            .AddArc("clear-buffer", "end")
            .Build();

        // Assert
        var resetArc = workflow.Arcs.OfType<ResetArc>().Single();
        resetArc.PreserveTokenData.Should().BeTrue();
    }

    [Fact]
    public void FluentBuilder_ConnectMethod_Should_CreateNormalArc()
    {
        // Arrange & Act
        var workflow = new WorkflowBuilder("connect-workflow")
            .AddSourcePlace("start")
            .AddSinkPlace("end")
            .AddTransition("process")
            .Connect("start", "process")
            .Connect("process", "end")
            .Build();

        // Assert
        workflow.IsWorkflowNet().Should().BeTrue();
        workflow.Arcs.Should().HaveCount(2);
        workflow.Arcs.Should().AllBeOfType<NormalArc>();
    }

    [Fact]
    public void FluentBuilder_BuildAndValidate_Should_ThrowOnInvalidWorkflow()
    {
        // Arrange
        var builder = new WorkflowBuilder("invalid-workflow")
            .AddSourcePlace("start1")
            .AddSourcePlace("start2") // Invalid: multiple sources
            .AddSinkPlace("end")
            .AddTransition("t1")
            .AddArc("start1", "t1")
            .AddArc("start2", "t1")
            .AddArc("t1", "end");

        // Act & Assert
        builder.Invoking(b => b.BuildAndValidate())
            .Should().Throw<InvalidOperationException>()
            .WithMessage("*one SourcePlace*");
    }

    [Fact]
    public void FluentBuilder_Should_CreateComplexOrderProcessingWorkflow()
    {
        // Arrange & Act
        var workflow = new WorkflowBuilder("order-processing")
            .AddSourcePlace("new-order")
            .AddPlace("validated")
            .AddPlace("payment-pending")
            .AddPlace("payment-approved")
            .AddPlace("payment-declined")
            .AddPlace("fulfillment-ready")
            .AddSinkPlace("completed")
            .AddSinkPlace("cancelled")
            // Validation
            .AddTransition("validate-order")
            // Payment processing (async)
            .AddMessageTransition("process-payment", "PaymentRequest", "orderId")
            // Conditional routing on payment result
            .AddTransition("route-payment-result")
            .AddTransition("fulfill-order")
            .AddTransition("cancel-order")
            // Build the flow
            .AddArc("new-order", "validate-order")
            .AddArc("validate-order", "validated")
            .AddArc("validated", "process-payment")
            .AddArc("process-payment", "payment-pending")
            .AddArc("payment-pending", "route-payment-result")
            // Conditional branches
            .AddArc("route-payment-result", "payment-approved", ctx => 
                ctx.TryGetValue("paymentStatus", out object? status) && status is string s && s == "approved")
            .AddArc("route-payment-result", "payment-declined", ctx => 
                ctx.TryGetValue("paymentStatus", out object? status) && status is string s && s == "declined")
            // Fulfillment or cancellation
            .AddArc("payment-approved", "fulfill-order")
            .AddArc("fulfill-order", "completed")
            .AddArc("payment-declined", "cancel-order")
            .AddArc("cancel-order", "cancelled")
            .Build();

        // Assert
        workflow.Name.Should().Be("order-processing");
        workflow.Places.Should().HaveCount(8);
        workflow.Transitions.Should().HaveCount(5);
        
        // Has message transition for async payment
        workflow.Transitions.OfType<MessageTransition>().Should().HaveCount(1);
        
        // Has conditional routing
        var conditionalArcs = workflow.Arcs
            .Where(a => a.Source.Id == "route-payment-result" && a.Guard != null)
            .ToList();
        conditionalArcs.Should().HaveCount(2);
    }
}
