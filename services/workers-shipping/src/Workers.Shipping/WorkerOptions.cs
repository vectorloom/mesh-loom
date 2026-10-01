using BuildingBlocks.Messaging.Workers;

namespace Workers.Shipping;

/// <summary>Messaging settings for this worker (section "Worker"): the shared redelivery
/// settings plus the queue it listens on.</summary>
public sealed class WorkerOptions : WorkerEndpointOptions
{
    /// <summary>The queue ArrangeShipmentConsumer listens on, where Workers.Payment sends
    /// ArrangeShipment.</summary>
    public string ShippingQueue { get; set; } = "shipping-queue";
}
