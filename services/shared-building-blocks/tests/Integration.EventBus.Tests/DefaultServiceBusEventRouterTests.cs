using Integration.EventBus.Events;
using Integration.EventBus.ServiceBus;

namespace Integration.EventBus.Tests;

public class DefaultServiceBusEventRouterTests
{
    private readonly DefaultServiceBusEventRouter _router = new();

    [Fact]
    public void OrderPlaced_RoutesToTriggerQueueOnly()
    {
        // The command queues are driven by the workers step by step (Milestone 3c/3d), not by
        // fanning OrderPlaced out to all of them at once.
        var orderPlaced = new OrderPlaced(Guid.NewGuid(), DateTimeOffset.UtcNow, Guid.NewGuid(), "customer-1", 42m, []);

        var queues = _router.GetQueueNames(orderPlaced);

        Assert.Equal(["order-placed-trigger"], queues);
    }

    [Fact]
    public void OrderPlacedFlaggedForReview_RoutesNowhere()
    {
        // PendingReview orders must not start fulfillment; Event Grid still announces them.
        var orderPlaced = new OrderPlaced(
            Guid.NewGuid(), DateTimeOffset.UtcNow, Guid.NewGuid(), "customer-1", 5000m, [], RequiresReview: true);

        var queues = _router.GetQueueNames(orderPlaced);

        Assert.Empty(queues);
    }

    [Fact]
    public void OrderPlacedNotFlagged_RoutesToTriggerQueue()
    {
        var orderPlaced = new OrderPlaced(
            Guid.NewGuid(), DateTimeOffset.UtcNow, Guid.NewGuid(), "customer-1", 5000m, [], RequiresReview: false);

        Assert.Equal(["order-placed-trigger"], _router.GetQueueNames(orderPlaced));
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
