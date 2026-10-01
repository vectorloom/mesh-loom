using BuildingBlocks.Messaging.Workers;

namespace Workers.Inventory;

/// <summary>Messaging settings for this worker (section "Worker"): the shared redelivery
/// settings plus the queue it listens on.</summary>
public sealed class WorkerOptions : WorkerEndpointOptions
{
    /// <summary>
    /// The queue OrderPlacedConsumer listens on. TODO(Milestone 4): temporary. The saga takes
    /// over order-placed-trigger and this worker moves to its own command queue.
    /// </summary>
    public string OrderPlacedQueue { get; set; } = "order-placed-trigger";
}
