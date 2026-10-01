namespace Integration.EventBus.EventGrid;

/// <summary>
/// Implemented by the owning service's Infrastructure project (e.g. Orders.Infrastructure),
/// backed by whatever EF Core DbContext holds its EventGridOutboxMessages table. Kept as an
/// interface here so Integration.EventBus never references a specific service's DbContext —
/// the same Domain-vs-Contracts boundary docs/coding-standards.md draws for everything else.
/// </summary>
public interface IEventGridOutboxWriter
{
    /// <summary>
    /// Enqueues <paramref name="notification"/> for later delivery. It is already the
    /// data-minimized notification, so the outbox row never holds more than Event Grid will.
    /// Must NOT call SaveChangesAsync — the caller (a MediatR command handler) persists this row
    /// in the same SaveChangesAsync call that writes the aggregate itself and the MassTransit
    /// outbox row, so a crash between "order saved" and "event enqueued" can't happen
    /// (docs/coding-standards.md, "Transactional outbox, not a bare dual write").
    /// </summary>
    Task EnqueueAsync(EventGridNotification notification, CancellationToken cancellationToken = default);
}
