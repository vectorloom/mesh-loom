namespace BuildingBlocks.Messaging.Workers;

/// <summary>
/// Redelivery settings every worker endpoint shares, bound from the "Worker" configuration
/// section. A worker's own options class derives from this one to add its queue name.
/// </summary>
public class WorkerEndpointOptions
{
    public const string SectionName = "Worker";

    /// <summary>The second, slower retry stage when Worker:DelayedRedeliveryIntervals isn't
    /// configured: 30 s, then 2 min, then 5 min.</summary>
    public static readonly IReadOnlyList<TimeSpan> DefaultDelayedRedeliveryIntervals =
        [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)];

    /// <summary>
    /// Must match MaxDeliveryCount for the worker's queue in infra/servicebus-config/Config.json
    /// (each worker has a test asserting it does). Reported on every MessageDeadLettered event so
    /// an alert shows how many deliveries the message had.
    /// </summary>
    public int MaxDeliveryCount { get; set; } = 5;

    /// <summary>
    /// Delays between delayed redeliveries, after the in-process retries are exhausted. Each one
    /// re-sends the message to its own queue as a Service Bus scheduled message. Null or empty
    /// means <see cref="DefaultDelayedRedeliveryIntervals"/>. An array with no default in code,
    /// because the configuration binder appends to an existing collection instead of replacing it.
    /// </summary>
    public TimeSpan[]? DelayedRedeliveryIntervals { get; set; }

    public IReadOnlyList<TimeSpan> EffectiveDelayedRedeliveryIntervals =>
        DelayedRedeliveryIntervals is { Length: > 0 } configured ? configured : DefaultDelayedRedeliveryIntervals;
}
