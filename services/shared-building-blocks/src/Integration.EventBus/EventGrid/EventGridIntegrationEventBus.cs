namespace Integration.EventBus.EventGrid;

/// <summary>
/// The Event Grid leg of integration-event delivery. Deliberately does NOT call
/// EventGridPublisherClient here — per docs/coding-standards.md ("Transactional outbox, not a
/// bare dual write"), nothing goes over the network synchronously inside the request. This just
/// writes an outbox row via the owning service's IEventGridOutboxWriter; a separate
/// EventGridOutboxDispatcher BackgroundService (Orders.Infrastructure) delivers it for real
/// after the transaction that wrote it commits.
/// </summary>
public sealed class EventGridIntegrationEventBus(IEventGridOutboxWriter outboxWriter)
{
    public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
        where TEvent : IIntegrationEvent
        => outboxWriter.EnqueueAsync(@event, cancellationToken);
}
