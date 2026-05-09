using System;
using System.Threading.Tasks;
using VibeWorkflow.PetriNet;
using VibeWorkflow.WorkflowNet;

namespace PaymentRiskAssessment;

// ── Phase 4: Parallel post-transaction housekeeping ───────────────────────────
//
// These two activities run concurrently after every path (approved or declined).
// Both operate on the final merged token, which carries the outcome fields set
// by whichever transaction path executed above.

public class UpdateRiskModelActivity : Activity
{
    private readonly IRiskModelService _riskModel;

    public UpdateRiskModelActivity(IRiskModelService riskModel)
    {
        _riskModel = riskModel;
        Id = "update-risk-model";
    }

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var txnId   = incomingToken.Data["transactionId"].ToString()!;
        var score   = incomingToken.Data.TryGetValue("compositeRiskScore", out var cs) && cs is int s ? s : 0;
        var outcome = incomingToken.Data.TryGetValue("transactionStatus",  out var ts) ? ts?.ToString() ?? "Unknown" : "Unknown";
        var stepUp  = incomingToken.Data.TryGetValue("stepUpAuthUsed",     out var su) && su is true;

        Log(context, $"Updating risk model — txn: {txnId}, score: {score}/100, outcome: {outcome}, step-up: {stepUp}");

        await _riskModel.UpdateAsync(txnId, score, outcome, stepUp);

        Log(context, "Risk model updated — outcome will improve future scoring for this user/merchant pair");

        var output = CopyData(incomingToken);
        output.SetValue("riskModelUpdated", true);
        return output;
    }
}

public class SendNotificationActivity : Activity
{
    private readonly INotificationService _notificationService;

    public SendNotificationActivity(INotificationService notificationService)
    {
        _notificationService = notificationService;
        Id = "send-notification";
    }

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var userId  = incomingToken.Data["userId"].ToString()!;
        var amount  = Convert.ToDecimal(incomingToken.Data["amount"]);
        var outcome = incomingToken.Data.TryGetValue("transactionStatus", out var ts) ? ts?.ToString() ?? "Unknown" : "Unknown";
        var auth    = incomingToken.Data.TryGetValue("authorizationCode", out var ac) ? ac?.ToString() : null;
        var reason  = incomingToken.Data.TryGetValue("declineReason",     out var dr) ? dr?.ToString() : null;

        string subject, body;
        if (outcome == "Approved")
        {
            subject = $"Transaction approved — ${amount:F2}";
            body    = $"Your payment of ${amount:F2} was approved. Authorization code: {auth}";
        }
        else
        {
            subject = $"Transaction declined — ${amount:F2}";
            body    = $"Your payment of ${amount:F2} was declined. Reason: {reason}";
        }

        Log(context, $"Sending transaction notification to user: {userId}  ({outcome})");

        await _notificationService.SendAsync(userId, subject, body);

        Log(context, $"Notification sent — \"{subject}\"");

        var output = CopyData(incomingToken);
        output.SetValue("notificationSent", true);
        return output;
    }
}
