namespace Integration.EventBus.EventGrid;

/// <summary>
/// The Event Grid leg of integration-event delivery. Deliberately does NOT call Event Grid here:
/// per docs/coding-standards.md ("Transactional outbox, not a bare dual write"), nothing goes over
/// the network synchronously inside the request. This maps the event to its data-minimized
/// notification (<see cref="EventGridNotifications.From"/>) and writes an outbox row via the
/// owning service's IEventGridOutboxWriter. A separate EventGridOutboxDispatcher
/// BackgroundService (Orders.Infrastructure) publishes it to the namespace topic after the
/// transaction that wrote it commits.
/// </summary>
public sealed class EventGridIntegrationEventBus(IEventGridOutboxWriter outboxWriter)
{
    public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
        where TEvent : IIntegrationEvent
        => outboxWriter.EnqueueAsync(EventGridNotifications.From(@event), cancellationToken);
}
