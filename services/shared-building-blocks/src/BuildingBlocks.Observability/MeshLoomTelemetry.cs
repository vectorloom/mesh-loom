using System.Diagnostics;

namespace BuildingBlocks.Observability;

/// <summary>
/// The names our own telemetry is published under, defined once. Every host's tracer and meter
/// providers listen to them (<see cref="ObservabilityExtensions.AddObservability"/>).
/// </summary>
public static class MeshLoomTelemetry
{
    /// <summary>The ActivitySource and Meter prefix. Spans we create ourselves (the Event Grid
    /// publish, the notification handler) come from <see cref="ActivitySource"/>.</summary>
    public const string Name = "MeshLoom";

    public static readonly ActivitySource ActivitySource = new(Name);

    /// <summary>Span attribute holding the order's id, wherever the OrderId is known (the
    /// Serilog LogContext gets the same value as "OrderId").</summary>
    public const string OrderIdTag = "order.id";

    /// <summary>Tags the current span with the order's id. A no-op without a current span.</summary>
    public static void TagOrder(Guid orderId) => Activity.Current?.SetTag(OrderIdTag, orderId.ToString());
}
