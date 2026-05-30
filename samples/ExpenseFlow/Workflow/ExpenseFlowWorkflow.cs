using Marcato.WorkflowNet;

namespace ExpenseFlow.Workflow;

/// <summary>
/// The expense-approval workflow. Exercises every messaging primitive in Marcato:
///
///   • <b>Decision</b> on the submitted amount: small expenses auto-approve, large ones go to manager.
///   • <b>ReceiveOrTimeout</b> waiting for the manager's <c>manager-decision</c> message, with a
///     48-hour timeout that routes to a VP escalation.
///   • <b>Nested Decision</b> on the manager's response (approve vs reject) once the reply arrives.
///   • Multiple message <b>publishes</b> from activities (review request, finance handoff,
///     escalation, final outcome).
///
/// Durable: every event flows through <see cref="IWorkflowEventLog"/>; snapshots taken at every
/// message-wait park let the workflow host restart mid-flight without losing in-flight expenses.
///
/// Build-time only: this method just assembles the <see cref="WorkflowNet"/>. Wiring engine,
/// stores, Kafka, and DI happens in the Host project.
/// </summary>
public static class ExpenseFlowWorkflow
{
    public const string WorkflowName = "expense-flow";

    public static WorkflowNet Build() => new ActivityWorkflowBuilder(WorkflowName)
        .Activity(new ValidateExpenseActivity())

        .Decision("amount-check", amount => amount
            .Then(
                ctx => (decimal)ctx[Messages.Fields.Amount] > Messages.ManagerReviewThreshold,
                overThreshold => overThreshold
                    .Activity(new PublishManagerReviewRequestActivity())

                    .ReceiveOrTimeout(
                        messageType: Messages.MessageTypes.ManagerDecision,
                        correlationKey: Messages.Fields.InstanceId,

                        onReply: reply => reply
                            // Engine merges the Resume payload onto the token before this
                            // decision evaluates, so 'decision' is whatever the manager sent.
                            .Decision("manager-routing", route => route
                                .Then(
                                    ctx => (string)ctx[Messages.Fields.Decision] == Messages.Decisions.Approve,
                                    approved => approved.Activity(new SendToFinanceActivity()))
                                .Else(
                                    rejected => rejected.Activity(new RecordRejectionActivity()))),

                        timeout: Messages.ManagerReviewTimeout,
                        onTimeout: late => late.Activity(new EscalateToVpActivity())))

            .Else(
                underThreshold => underThreshold.Activity(new AutoApproveActivity())))

        .Activity(new PublishOutcomeActivity())
        .Build();
}
