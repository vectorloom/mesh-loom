using Integration.EventBus.Events;
using Integration.EventBus.ServiceBus;

namespace Integration.EventBus.Tests;

public class DefaultServiceBusEventRouterTests
{
    private readonly DefaultServiceBusEventRouter _router = new();

    [Fact]
    public void OrderPlaced_RoutesToTriggerAndAllThreeCommandQueues()
    {
        var orderPlaced = new OrderPlaced(Guid.NewGuid(), DateTimeOffset.UtcNow, Guid.NewGuid(), "customer-1", 42m, []);

        var queues = _router.GetQueueNames(orderPlaced);

        Assert.Equal(
            ["order-placed-trigger", "payment-queue", "inventory-queue", "shipping-queue"],
            queues);
    }

    [Fact]
    public void OrderCancelled_RoutesToTriggerQueueOnly()
    {
        var orderCancelled = new OrderCancelled(Guid.NewGuid(), DateTimeOffset.UtcNow, Guid.NewGuid(), "customer changed mind");

        var queues = _router.GetQueueNames(orderCancelled);

        Assert.Equal(["order-placed-trigger"], queues);
    }

    [Fact]
    public void UnknownEventType_Throws()
    {
        Assert.Throws<NotSupportedException>(() => _router.GetQueueNames(new UnroutedEvent()));
    }

    private sealed record UnroutedEvent : IIntegrationEvent
    {
        public Guid EventId => Guid.NewGuid();

        public DateTimeOffset OccurredAtUtc => DateTimeOffset.UtcNow;
    }
}
