using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using VibeWorkflow.PetriNet;
using VibeWorkflow.WorkflowNet;

namespace OrderFulfillment;

// ─── Activities ──────────────────────────────────────────────────────────────
//
// Each activity carries the accumulated token data forward by calling CopyData,
// then sets only the keys it owns.  Activities are stateless and idempotent:
// re-running one with the same inputs produces the same outputs — a requirement
// for safe restart when a TransitionStarted event has no matching
// TransitionCompleted in the event log.

public class ValidateOrderActivity : Activity
{
    public override Task<TokenData> Execute(IActivityContext ctx, IToken token)
    {
        var result = CopyData(token);
        result.SetValue("orderValid", true);
        result.SetValue("validatedAt", DateTime.UtcNow.ToString("o"));
        ctx.Logger.LogInformation(
            "Step 1 [ValidateOrder]    — order {OrderId} valid, customer {CustomerId} verified",
            token.Data["orderId"], token.Data["customerId"]);
        return Task.FromResult(result);
    }
}

public class ReserveInventoryActivity : Activity
{
    public override Task<TokenData> Execute(IActivityContext ctx, IToken token)
    {
        var result = CopyData(token);
        var qty = (int)token.Data["quantity"];
        var reservationId = $"RES-{Guid.NewGuid().ToString()[..8].ToUpper()}";
        result.SetValue("reservationId", reservationId);
        result.SetValue("reservedAt", DateTime.UtcNow.ToString("o"));
        ctx.Logger.LogInformation(
            "Step 2 [ReserveInventory] — {Qty} units reserved (id: {Res})",
            qty, reservationId);
        return Task.FromResult(result);
    }
}

public class ProcessPaymentActivity : Activity
{
    public override Task<TokenData> Execute(IActivityContext ctx, IToken token)
    {
        var result = CopyData(token);
        var amount = (decimal)token.Data["totalAmount"];
        var paymentId = $"PAY-{Guid.NewGuid().ToString()[..8].ToUpper()}";
        result.SetValue("paymentConfirmationId", paymentId);
        result.SetValue("chargedAt", DateTime.UtcNow.ToString("o"));
        ctx.Logger.LogInformation(
            "Step 3 [ProcessPayment]   — ${Amount:F2} charged (confirmation: {PayId})",
            amount, paymentId);
        return Task.FromResult(result);
    }
}

public class PackageItemsActivity : Activity
{
    public override Task<TokenData> Execute(IActivityContext ctx, IToken token)
    {
        var result = CopyData(token);
        var qty = (int)token.Data["quantity"];
        var packageId = $"PKG-{Guid.NewGuid().ToString()[..8].ToUpper()}";
        result.SetValue("packageId", packageId);
        result.SetValue("packagedAt", DateTime.UtcNow.ToString("o"));
        ctx.Logger.LogInformation(
            "Step 4 [PackageItems]     — {Qty} item(s) packed (package: {Pkg})",
            qty, packageId);
        return Task.FromResult(result);
    }
}

public class ShipOrderActivity : Activity
{
    public override Task<TokenData> Execute(IActivityContext ctx, IToken token)
    {
        var result = CopyData(token);
        var tracking = $"1Z{Guid.NewGuid().ToString()[..12].ToUpper().Replace("-", "")}";
        result.SetValue("trackingNumber", tracking);
        result.SetValue("carrier", "FedEx");
        result.SetValue("shippedAt", DateTime.UtcNow.ToString("o"));
        ctx.Logger.LogInformation(
            "Step 5 [ShipOrder]        — dispatched via FedEx (tracking: {Track})",
            tracking);
        return Task.FromResult(result);
    }
}

public class SendConfirmationActivity : Activity
{
    public override Task<TokenData> Execute(IActivityContext ctx, IToken token)
    {
        var result = CopyData(token);
        result.SetValue("confirmationSentAt", DateTime.UtcNow.ToString("o"));
        ctx.Logger.LogInformation(
            "Step 6 [SendConfirmation] — confirmation email sent to {Email}",
            token.Data["customerEmail"]);
        return Task.FromResult(result);
    }
}
