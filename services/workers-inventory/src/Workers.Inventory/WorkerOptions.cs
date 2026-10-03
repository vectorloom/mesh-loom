using BuildingBlocks.Messaging.Workers;

namespace Workers.Inventory;

/// <summary>Messaging settings for this worker (section "Worker"): the shared redelivery
/// settings plus the queue it listens on.</summary>
public sealed class WorkerOptions : WorkerEndpointOptions
{
    /// <summary>The queue the saga sends ReserveInventory and ReleaseInventory to (Milestone 4).
    /// Until then this worker consumed order-placed-trigger as a stand-in.</summary>
    public string InventoryQueue { get; set; } = "inventory-queue";
}
