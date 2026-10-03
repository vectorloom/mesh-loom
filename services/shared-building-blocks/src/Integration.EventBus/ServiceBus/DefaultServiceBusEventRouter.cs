using Integration.EventBus.Events;

namespace Integration.EventBus.ServiceBus;

/// <summary>
/// The routing table docs/architecture.md section 2 describes. As of Milestone 3a, OrderPlaced
/// goes ONLY to order-placed-trigger, not fanned out to every command queue at once (which would
/// let payment and shipping run before stock is reserved). The steps are driven one at a time:
/// by the workers sending each other commands in Milestone 3, and since Milestone 4 by the Order
/// Fulfillment saga, which starts from order-placed-trigger and sends each worker its command. As of Milestone 3b, an
/// OrderPlaced with RequiresReview = true (flagged by the fraud check, order is PendingReview)
/// routes to NO queue, so fulfillment never starts for it; ServiceBusIntegrationEventBus treats
/// the empty list as a no-op, and the Event Grid leg still announces the order. OrderCancelled
/// only needs the trigger queue.
/// </summary>
public sealed class DefaultServiceBusEventRouter : IServiceBusEventRouter
{
    public IReadOnlyCollection<string> GetQueueNames(IIntegrationEvent @event) => @event switch
    {
        OrderPlaced { RequiresReview: true } => [],
        OrderPlaced => ["order-placed-trigger"],
        OrderCancelled => ["order-placed-trigger"],
        _ => throw new NotSupportedException(
            $"No Service Bus routing configured for event type '{@event.GetType().Name}'."),
    };
}
