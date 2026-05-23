using VibeWorkflow.WorkflowNet;

namespace OrderFulfillment;

/// <summary>
/// Six-step linear order fulfilment workflow used to demonstrate restartability.
///
/// The workflow is deliberately simple so the focus stays on the crash/restart
/// mechanics rather than branching or concurrency.  Program.cs runs the first
/// two steps, saves a snapshot, simulates a crash, then reconstructs the instance
/// from the snapshot and runs the remaining four steps in a fresh engine.
/// </summary>
public class OrderFulfillmentWorkflow
{
    public WorkflowNet Build() =>
        new ActivityWorkflowBuilder("order-fulfillment")
            .Activity(new ValidateOrderActivity())
            .Activity(new ReserveInventoryActivity())
            .Activity(new ProcessPaymentActivity())
            .Activity(new PackageItemsActivity())
            .Activity(new ShipOrderActivity())
            .Activity(new SendConfirmationActivity())
            .Build();
}
