namespace Orders.Infrastructure.Outbox;

/// <summary>
/// The hand-rolled Event Grid leg of the transactional outbox (the Service Bus leg uses
/// MassTransit's own EF Core outbox tables instead — see docs/coding-standards.md,
/// "Transactional outbox, not a bare dual write"). A row is written in the same
/// SaveChangesAsync call as the aggregate it describes; EventGridOutboxDispatcher polls for
/// DispatchedAtUtc == null rows and delivers them for real after that transaction commits.
/// </summary>
public class EventGridOutboxMessage
{
    /// <summary>The integration event's id, published as the CloudEvent id.</summary>
    public Guid EventId { get; set; }

    /// <summary>The CloudEvent type, e.g. "MeshLoom.Orders.OrderPlaced.v1". Rows written before
    /// Milestone 3e hold the CLR event name instead ("OrderPlaced"), see
    /// <see cref="EventGridEventTypeRegistry"/>.</summary>
    public required string EventType { get; set; }

    /// <summary>The CloudEvent subject, e.g. "orders/{OrderId}". Null only on pre-3e rows.</summary>
    public string? Subject { get; set; }

    /// <summary>The CloudEvent data: the data-minimized notification contract, already
    /// serialized. Pre-3e rows hold the full integration event.</summary>
    public required string PayloadJson { get; set; }

    public DateTimeOffset OccurredAtUtc { get; set; }

    public DateTimeOffset? DispatchedAtUtc { get; set; }

    /// <summary>
    /// Milestone 6: the W3C trace context (traceparent) of the request that wrote the row, so the
    /// publish, which the dispatcher does later from a background loop, continues the order's
    /// trace instead of starting its own. Trace context only: no payload, nothing about the order.
    /// Null on rows written outside any trace, and on rows written before Milestone 6.
    /// </summary>
    public string? TraceParent { get; set; }
}
