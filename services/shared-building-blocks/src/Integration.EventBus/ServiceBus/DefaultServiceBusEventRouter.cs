using Integration.EventBus.Events;

namespace Integration.EventBus.ServiceBus;

/// <summary>
/// The routing table docs/architecture.md section 2 describes: OrderPlaced fans out to the
/// saga's reliable start signal (order-placed-trigger) plus all three command queues in one
/// shot, since nothing orchestrates them yet (that lands in Milestone 3+, at which point the
/// command queues move behind the saga instead of being fanned out directly). OrderCancelled
/// only needs the saga trigger — there's no independent payment/inventory/shipping action to
/// take on cancellation alone.
/// </summary>
public sealed class DefaultServiceBusEventRouter : IServiceBusEventRouter
{
    public IReadOnlyCollection<string> GetQueueNames(IIntegrationEvent @event) => @event switch
    {
        OrderPlaced => ["order-placed-trigger", "payment-queue", "inventory-queue", "shipping-queue"],
        OrderCancelled => ["order-placed-trigger"],
        _ => throw new NotSupportedException(
            $"No Service Bus routing configured for event type '{@event.GetType().Name}'."),
    };
}
