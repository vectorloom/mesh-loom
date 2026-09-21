namespace Integration.EventBus;

/// <summary>
/// The single publish call a producer (e.g. Orders.Api) uses. CompositeIntegrationEventBus is
/// the only production registration of this interface — it fans one PublishAsync call out to
/// both the Service Bus and Event Grid legs, so callers never know two independent deliveries
/// happen underneath (docs/architecture.md section 2).
/// </summary>
public interface IIntegrationEventBus
{
    Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
        where TEvent : IIntegrationEvent;
}
