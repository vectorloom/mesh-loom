using BuildingBlocks.Messaging.Workers;

namespace Workers.Erp;

/// <summary>Messaging settings for this worker (section "Worker"): the shared redelivery
/// settings plus the queue it listens on.</summary>
public sealed class WorkerOptions : WorkerEndpointOptions
{
    /// <summary>The queue the saga sends SubmitOrderToErp to.</summary>
    public string ErpQueue { get; set; } = "erp-queue";
}
