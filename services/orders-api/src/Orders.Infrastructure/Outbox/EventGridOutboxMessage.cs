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
    public Guid EventId { get; set; }

    public required string EventType { get; set; }

    public required string PayloadJson { get; set; }

    public DateTimeOffset OccurredAtUtc { get; set; }

    public DateTimeOffset? DispatchedAtUtc { get; set; }
}
