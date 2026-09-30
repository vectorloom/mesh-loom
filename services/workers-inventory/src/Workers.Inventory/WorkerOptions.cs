namespace Workers.Inventory;

/// <summary>Messaging settings for this worker (section "Worker").</summary>
public sealed class WorkerOptions
{
    public const string SectionName = "Worker";

    /// <summary>
    /// The queue OrderPlacedConsumer listens on. TODO(Milestone 4): temporary -- the saga takes
    /// over order-placed-trigger and this worker moves to its own command queue.
    /// </summary>
    public string OrderPlacedQueue { get; set; } = "order-placed-trigger";

    /// <summary>
    /// Must match MaxDeliveryCount for <see cref="OrderPlacedQueue"/> in
    /// infra/servicebus-config/Config.json (a test asserts it does). Reported on every
    /// MessageDeadLettered event so an alert shows how many deliveries the message had.
    /// </summary>
    public int MaxDeliveryCount { get; set; } = 5;
}
