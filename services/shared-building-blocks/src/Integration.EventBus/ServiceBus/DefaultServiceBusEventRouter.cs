using Integration.EventBus.Events;

namespace Integration.EventBus.ServiceBus;

/// <summary>
/// The routing table docs/architecture.md section 2 describes. As of Milestone 3a, OrderPlaced
/// goes ONLY to order-placed-trigger: the Inventory -> payment-queue -> shipping-queue chain is
/// driven step by step by the workers (Milestone 3c/3d) sending explicit command messages once
/// the previous step succeeds, not by fanning the event out to every command queue at once
/// (which would let payment and shipping run before stock is reserved). OrderCancelled likewise
/// only needs the trigger queue.
/// </summary>
public sealed class DefaultServiceBusEventRouter : IServiceBusEventRouter
{
    public IReadOnlyCollection<string> GetQueueNames(IIntegrationEvent @event) => @event switch
    {
        OrderPlaced => ["order-placed-trigger"],
        OrderCancelled => ["order-placed-trigger"],
        _ => throw new NotSupportedException(
            $"No Service Bus routing configured for event type '{@event.GetType().Name}'."),
    };
}
