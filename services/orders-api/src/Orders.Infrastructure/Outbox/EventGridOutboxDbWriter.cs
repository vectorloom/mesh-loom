using Integration.EventBus.EventGrid;

namespace Orders.Infrastructure.Outbox;

/// <summary>
/// Backs Integration.EventBus's IEventGridOutboxWriter with OrdersDbContext. Only adds to the
/// change tracker -- never calls SaveChangesAsync itself, so this row commits atomically with
/// whatever aggregate write the caller (a MediatR command handler) is already making. The row
/// holds exactly what will be published (the data-minimized notification), never the full
/// integration event.
/// </summary>
public class EventGridOutboxDbWriter(OrdersDbContext db) : IEventGridOutboxWriter
{
    public Task EnqueueAsync(EventGridNotification notification, CancellationToken cancellationToken = default)
    {
        db.EventGridOutboxMessages.Add(new EventGridOutboxMessage
        {
            EventId = notification.EventId,
            EventType = notification.Type,
            Subject = notification.Subject,
            PayloadJson = notification.DataJson,
            OccurredAtUtc = notification.OccurredAtUtc,
            DispatchedAtUtc = null,
        });

        return Task.CompletedTask;
    }
}
