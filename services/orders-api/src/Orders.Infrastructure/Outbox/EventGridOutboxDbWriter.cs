using System.Text.Json;
using Integration.EventBus;
using Integration.EventBus.EventGrid;

namespace Orders.Infrastructure.Outbox;

/// <summary>
/// Backs Integration.EventBus's IEventGridOutboxWriter with OrdersDbContext. Only adds to the
/// change tracker -- never calls SaveChangesAsync itself, so this row commits atomically with
/// whatever aggregate write the caller (a MediatR command handler) is already making.
/// </summary>
public class EventGridOutboxDbWriter(OrdersDbContext db) : IEventGridOutboxWriter
{
    public Task EnqueueAsync(IIntegrationEvent @event, CancellationToken cancellationToken = default)
    {
        db.EventGridOutboxMessages.Add(new EventGridOutboxMessage
        {
            EventId = @event.EventId,
            EventType = @event.GetType().Name,
            PayloadJson = JsonSerializer.Serialize(@event, @event.GetType()),
            OccurredAtUtc = @event.OccurredAtUtc,
            DispatchedAtUtc = null,
        });

        return Task.CompletedTask;
    }
}
