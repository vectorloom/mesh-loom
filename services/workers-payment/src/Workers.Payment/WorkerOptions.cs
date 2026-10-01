using BuildingBlocks.Messaging.Workers;

namespace Workers.Payment;

/// <summary>Messaging settings for this worker (section "Worker"): the shared redelivery
/// settings plus the queue it listens on.</summary>
public sealed class WorkerOptions : WorkerEndpointOptions
{
    /// <summary>The queue ChargePaymentConsumer listens on, where Workers.Inventory sends
    /// ChargePayment.</summary>
    public string PaymentQueue { get; set; } = "payment-queue";
}
