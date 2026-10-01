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
}
