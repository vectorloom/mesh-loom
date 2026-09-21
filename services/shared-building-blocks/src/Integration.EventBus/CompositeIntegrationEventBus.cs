using Integration.EventBus.EventGrid;
using Integration.EventBus.ServiceBus;

namespace Integration.EventBus;

/// <summary>
/// Makes IIntegrationEventBus.PublishAsync look like one call from a caller's perspective (e.g.
/// Orders.Api's CreateOrderCommandHandler) even though two independent deliveries happen
/// underneath — see docs/architecture.md section 2. This is the only production registration of
/// IIntegrationEventBus; the two legs are plain classes, not independently registered under the
/// same interface, so there's no ambiguity about which "IIntegrationEventBus" a consumer gets.
/// Both legs only enqueue into their own outbox synchronously; actual network delivery happens
/// later, after the caller's SaveChangesAsync commits.
/// </summary>
public sealed class CompositeIntegrationEventBus(
    ServiceBusIntegrationEventBus serviceBusBus,
    EventGridIntegrationEventBus eventGridBus) : IIntegrationEventBus
{
    public async Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
        where TEvent : IIntegrationEvent
    {
        await serviceBusBus.PublishAsync(@event, cancellationToken);
        await eventGridBus.PublishAsync(@event, cancellationToken);
    }
}
