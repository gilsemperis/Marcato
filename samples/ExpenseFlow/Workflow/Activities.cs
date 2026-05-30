using System.Collections.Generic;
using System.Threading.Tasks;
using Marcato.PetriNet;
using Marcato.WorkflowNet;
using Marcato.WorkflowNet.Kafka;
using Microsoft.Extensions.Logging;

namespace ExpenseFlow.Workflow;

// Activities are stateless. Every per-execution input arrives as the incoming token; every output
// goes onto a returned TokenData. Side-effecting activities (Kafka publishers) resolve their
// transport from the activity context's service provider — the engine's host wires the
// IMessagePublisher singleton; here we just consume it.

/// <summary>
/// Echo the submitted expense onto the token so downstream guards can read amount, employee, etc.
/// Real validation (categories, daily limits, attached receipts) would go here; for the demo we
/// just log + carry the data forward.
/// </summary>
public sealed class ValidateExpenseActivity : Activity
{
    public ValidateExpenseActivity() => Id = "validate-expense";

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context,
            $"Validating expense {incomingToken.Data[Messages.Fields.InstanceId]} " +
            $"for {incomingToken.Data[Messages.Fields.EmployeeId]} " +
            $"amount ${incomingToken.Data[Messages.Fields.Amount]}");
        return Task.FromResult(CopyData(incomingToken));
    }
}

/// <summary>
/// Publish a manager-review request to Kafka. The CLI's manager role consumes from this topic
/// and prompts a human; the human's response comes back via <c>expense.manager-decision</c> and
/// the engine's <c>ReceiveOrTimeout</c> wakes the workflow.
/// </summary>
public sealed class PublishManagerReviewRequestActivity : Activity
{
    public PublishManagerReviewRequestActivity() => Id = "publish-manager-review-request";

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var publisher = (IMessagePublisher)context.ServiceProvider.GetService(typeof(IMessagePublisher))!;
        var instanceId = (string)incomingToken.Data[Messages.Fields.InstanceId];
        var payload = new Dictionary<string, object>
        {
            [Messages.Fields.InstanceId]  = instanceId,
            [Messages.Fields.EmployeeId]  = incomingToken.Data[Messages.Fields.EmployeeId],
            [Messages.Fields.Amount]      = incomingToken.Data[Messages.Fields.Amount],
            [Messages.Fields.Description] = incomingToken.Data[Messages.Fields.Description]
        };

        // Key by instance id so partition order is per-instance — the manager CLI's consumer
        // sees one expense's lifecycle in causal order.
        await publisher.PublishAsync(Messages.Topics.ManagerReviewNeeded, instanceId, payload);
        Log(context, $"Published manager review request for {instanceId}");
        return CopyData(incomingToken);
    }
}

/// <summary>
/// Publish to Kafka that a sufficiently-small expense was auto-approved without manager review.
/// Sets <see cref="Messages.Fields.Outcome"/> = <c>approved</c> so the final notification can read it.
/// </summary>
public sealed class AutoApproveActivity : Activity
{
    public AutoApproveActivity() => Id = "auto-approve";

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, $"Auto-approved expense {incomingToken.Data[Messages.Fields.InstanceId]} (under threshold)");
        var result = CopyData(incomingToken);
        result.SetValue(Messages.Fields.Outcome, Messages.Outcomes.Approved);
        return Task.FromResult(result);
    }
}

/// <summary>
/// Sets <see cref="Messages.Fields.Outcome"/> = <c>approved</c> after a manager approval. Real
/// implementations would also create a finance handoff record / publish a finance-side event; for
/// the demo we just stamp the outcome and let <see cref="PublishOutcomeActivity"/> emit the final.
/// </summary>
public sealed class SendToFinanceActivity : Activity
{
    public SendToFinanceActivity() => Id = "send-to-finance";

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var publisher = (IMessagePublisher)context.ServiceProvider.GetService(typeof(IMessagePublisher))!;
        var instanceId = (string)incomingToken.Data[Messages.Fields.InstanceId];
        var payload = new Dictionary<string, object>
        {
            [Messages.Fields.InstanceId] = instanceId,
            [Messages.Fields.Amount]     = incomingToken.Data[Messages.Fields.Amount]
        };
        await publisher.PublishAsync(Messages.Topics.FinanceHandoff, instanceId, payload);

        Log(context, $"Approved expense {instanceId} forwarded to finance");
        var result = CopyData(incomingToken);
        result.SetValue(Messages.Fields.Outcome, Messages.Outcomes.Approved);
        return result;
    }
}

/// <summary>
/// Manager rejected the expense. Just stamps the outcome so the final notification can emit
/// "rejected" with the manager's optional comment.
/// </summary>
public sealed class RecordRejectionActivity : Activity
{
    public RecordRejectionActivity() => Id = "record-rejection";

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context,
            $"Manager rejected expense {incomingToken.Data[Messages.Fields.InstanceId]}" +
            (incomingToken.Data.ContainsKey(Messages.Fields.Comment)
                ? $" — {incomingToken.Data[Messages.Fields.Comment]}"
                : ""));
        var result = CopyData(incomingToken);
        result.SetValue(Messages.Fields.Outcome, Messages.Outcomes.Rejected);
        return Task.FromResult(result);
    }
}

/// <summary>
/// Fires when the manager-decision wait times out. Publishes an escalation message and stamps
/// the outcome as <c>escalated</c>.
/// </summary>
public sealed class EscalateToVpActivity : Activity
{
    public EscalateToVpActivity() => Id = "escalate-to-vp";

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var publisher = (IMessagePublisher)context.ServiceProvider.GetService(typeof(IMessagePublisher))!;
        var instanceId = (string)incomingToken.Data[Messages.Fields.InstanceId];
        var payload = new Dictionary<string, object>
        {
            [Messages.Fields.InstanceId]  = instanceId,
            [Messages.Fields.EmployeeId]  = incomingToken.Data[Messages.Fields.EmployeeId],
            [Messages.Fields.Amount]      = incomingToken.Data[Messages.Fields.Amount],
            [Messages.Fields.Description] = incomingToken.Data[Messages.Fields.Description]
        };
        await publisher.PublishAsync(Messages.Topics.Escalation, instanceId, payload);

        Log(context, $"Manager review for {instanceId} timed out — escalated to VP");
        var result = CopyData(incomingToken);
        result.SetValue(Messages.Fields.Outcome, Messages.Outcomes.Escalated);
        return result;
    }
}

/// <summary>
/// Final activity. Publishes the outcome to a fan-out topic the employee CLI listens on for the
/// "your expense was…" notification.
/// </summary>
public sealed class PublishOutcomeActivity : Activity
{
    public PublishOutcomeActivity() => Id = "publish-outcome";

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var publisher = (IMessagePublisher)context.ServiceProvider.GetService(typeof(IMessagePublisher))!;
        var instanceId = (string)incomingToken.Data[Messages.Fields.InstanceId];

        var payload = new Dictionary<string, object>
        {
            [Messages.Fields.InstanceId] = instanceId,
            [Messages.Fields.EmployeeId] = incomingToken.Data[Messages.Fields.EmployeeId],
            [Messages.Fields.Amount]     = incomingToken.Data[Messages.Fields.Amount],
            [Messages.Fields.Outcome]    = incomingToken.Data[Messages.Fields.Outcome]
        };
        if (incomingToken.Data.ContainsKey(Messages.Fields.Comment))
            payload[Messages.Fields.Comment] = incomingToken.Data[Messages.Fields.Comment];

        await publisher.PublishAsync(Messages.Topics.Completed, instanceId, payload);
        Log(context, $"Workflow {instanceId} complete: {incomingToken.Data[Messages.Fields.Outcome]}");
        return CopyData(incomingToken);
    }
}
