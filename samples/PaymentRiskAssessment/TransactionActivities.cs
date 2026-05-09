using System;
using System.Threading.Tasks;
using VibeWorkflow.PetriNet;
using VibeWorkflow.WorkflowNet;

namespace PaymentRiskAssessment;

// ── MFA step-up (high-risk path only) ────────────────────────────────────────

public class InitiateMfaChallengeActivity : Activity
{
    private readonly IMfaService _mfaService;

    public InitiateMfaChallengeActivity(IMfaService mfaService)
    {
        _mfaService = mfaService;
        Id = "initiate-mfa";
    }

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var userId = incomingToken.Data["userId"].ToString()!;
        var txnId  = incomingToken.Data["transactionId"].ToString()!;
        var amount = Convert.ToDecimal(incomingToken.Data["amount"]);

        Log(context, $"Risk score exceeds threshold — initiating step-up MFA for user: {userId}");

        var challenge = await _mfaService.InitiateChallengeAsync(userId, txnId);

        Log(context, $"MFA challenge sent via {challenge.Channel} to {challenge.MaskedDestination}  [id: {challenge.ChallengeId}]");

        var output = CopyData(incomingToken);
        output.SetValue("mfaChallengeId",  challenge.ChallengeId);
        output.SetValue("mfaChannel",      challenge.Channel);
        output.SetValue("mfaDestination",  challenge.MaskedDestination);
        output.SetValue("mfaStatus",       "Pending");
        output.SetValue("mfaPollAttempts", 0);
        return output;
    }
}

// PollMfaResponseActivity is used inside a Repeat loop.
// Each iteration increments mfaPollAttempts and may change mfaStatus.
// The loop exits when mfaStatus != "Pending" OR mfaPollAttempts >= 3.
public class PollMfaResponseActivity : Activity
{
    private readonly IMfaService _mfaService;

    public PollMfaResponseActivity(IMfaService mfaService)
    {
        _mfaService = mfaService;
        Id = "poll-mfa";
    }

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var challengeId  = incomingToken.Data["mfaChallengeId"].ToString()!;
        var prevAttempts = incomingToken.Data.TryGetValue("mfaPollAttempts", out var a) && a is int n ? n : 0;
        var attempt      = prevAttempts + 1;

        Log(context, $"Polling MFA response — attempt {attempt}/3  [id: {challengeId}]");

        var status = await _mfaService.PollResponseAsync(challengeId, attempt);

        Log(context, $"MFA status: {status}");

        var output = CopyData(incomingToken);
        output.SetValue("mfaStatus",       status);
        output.SetValue("mfaPollAttempts", attempt);
        return output;
    }
}

// ── Transaction execution ─────────────────────────────────────────────────────

public class ExecuteTransactionActivity : Activity
{
    private readonly IPaymentGateway _gateway;

    public ExecuteTransactionActivity(IPaymentGateway gateway)
    {
        _gateway = gateway;
        Id = "execute-txn";
    }

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var txnId      = incomingToken.Data["transactionId"].ToString()!;
        var amount     = Convert.ToDecimal(incomingToken.Data["amount"]);
        var merchantId = incomingToken.Data["merchantId"].ToString()!;
        var stepUp     = incomingToken.Data.TryGetValue("mfaStatus", out var ms) && ms as string == "Approved";

        var stepNote = stepUp ? " (step-up auth verified)" : "";
        Log(context, $"Sending authorization request to payment gateway — ${amount:F2} → {merchantId}{stepNote}");

        var result = await _gateway.ExecuteAsync(txnId, amount, merchantId);

        Log(context, $"Gateway response: {result.Message}   auth code: {result.AuthorizationCode}");

        var output = CopyData(incomingToken);
        output.SetValue("transactionStatus", "Approved");
        output.SetValue("authorizationCode", result.AuthorizationCode);
        output.SetValue("stepUpAuthUsed",    stepUp);
        return output;
    }
}

public class DeclineTransactionActivity : Activity
{
    public DeclineTransactionActivity() { Id = "decline-txn"; }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var txnId  = incomingToken.Data["transactionId"].ToString()!;
        var status = incomingToken.Data.TryGetValue("mfaStatus", out var ms) ? ms as string : null;

        var reason = status switch
        {
            "Denied"  => "Step-up authentication denied by user",
            "Pending" => "Step-up authentication timed out after 3 attempts",
            _         => "Risk score exceeded threshold"
        };

        Log(context, $"Declining transaction {txnId} — reason: {reason}");

        var output = CopyData(incomingToken);
        output.SetValue("transactionStatus", "Declined");
        output.SetValue("declineReason",     reason);
        return Task.FromResult(output);
    }
}

// ── Async fraud review queue (medium-risk path only) ─────────────────────────

public class QueueAsyncReviewActivity : Activity
{
    public QueueAsyncReviewActivity() { Id = "queue-review"; }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var txnId          = incomingToken.Data["transactionId"].ToString()!;
        var compositeScore = incomingToken.Data.TryGetValue("compositeRiskScore", out var cs) && cs is int s ? s : 0;
        var reviewId       = $"REVIEW-{Guid.NewGuid().ToString("N")[..8].ToUpper()}";

        Log(context, $"Transaction approved but composite score {compositeScore}/100 exceeds medium-risk threshold");
        Log(context, $"Queued for async fraud review — queue id: {reviewId}");

        var output = CopyData(incomingToken);
        output.SetValue("reviewQueueId", reviewId);
        return Task.FromResult(output);
    }
}
