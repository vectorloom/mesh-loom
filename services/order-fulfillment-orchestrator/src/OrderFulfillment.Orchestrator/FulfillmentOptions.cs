using OrderFulfillment.Orchestrator.Saga;

namespace OrderFulfillment.Orchestrator;

/// <summary>The saga's settings (section "Fulfillment"). Read by the starter and copied into
/// each instance's input (<see cref="SagaTimeouts"/>), never by the orchestrator itself.</summary>
public sealed class FulfillmentOptions
{
    public const string SectionName = "Fulfillment";

    /// <summary>
    /// How long a forward step waits for its reply. Longer than a worker's whole retry window (the
    /// in-process retries plus delayed redeliveries of 30 s, 2 min and 5 min, about 8 minutes), so
    /// a step doesn't time out while its command is still being retried: by then the command has
    /// either been handled or dead-lettered. Resubmitting a dead-lettered command after the saga
    /// has finished is safe: the compensation left a tombstone that refuses it
    /// (docs/adr/0011-compensation-tombstones-and-command-ttl.md).
    /// </summary>
    public TimeSpan StepTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How long a compensation waits for its reply. Same reasoning as
    /// <see cref="StepTimeout"/>.</summary>
    public TimeSpan CompensationTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Optional per-step overrides of <see cref="StepTimeout"/> (Milestone 4b), for
    /// example a short payment timeout to demonstrate a stale ChargePayment end to end. Each
    /// step's timeout is also its forward command's message time-to-live.</summary>
    public TimeSpan? InventoryTimeout { get; set; }

    public TimeSpan? PaymentTimeout { get; set; }

    public TimeSpan? ShipmentTimeout { get; set; }

    /// <summary>How long a finished saga's history is kept before the hourly purge removes it
    /// (Milestone 4b; <see cref="SagaHistoryPurge"/>).</summary>
    public TimeSpan HistoryRetention { get; set; } = TimeSpan.FromDays(7);

    public SagaTimeouts ToTimeouts() => new(StepTimeout, CompensationTimeout, InventoryTimeout, PaymentTimeout, ShipmentTimeout);
}
