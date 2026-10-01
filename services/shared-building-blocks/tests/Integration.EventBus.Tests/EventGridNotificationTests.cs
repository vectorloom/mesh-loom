using System.Text.Json;
using Integration.EventBus.EventGrid;
using Integration.EventBus.Events;
using Integration.EventBus.Notifications;

namespace Integration.EventBus.Tests;

/// <summary>
/// The Event Grid leg publishes a data-minimized notification, not the integration event: the
/// payment-method token and the shipping details that OrderPlaced carries for the Service Bus
/// workers must never reach the notifications/analytics fan-out (docs/architecture.md section 2).
/// </summary>
public class EventGridNotificationTests
{
    private const string Token = "pm_card_visa_4242424242424242";
    private const string RecipientName = "Ada Lovelace";
    private const string Address = "1 Analytical Engine Way, London";

    private static readonly OrderPlaced FullOrderPlaced = new(
        Guid.NewGuid(),
        new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero),
        Guid.NewGuid(),
        "customer-1",
        1234.50m,
        [new OrderPlacedLineItem(Guid.NewGuid(), 2, 600m), new OrderPlacedLineItem(Guid.NewGuid(), 1, 34.50m)],
        PaymentMethodToken: Token,
        RecipientName: RecipientName,
        ShippingAddress: Address,
        RequiresReview: true);

    [Fact]
    public void OrderPlacedPayload_ContainsNeitherTheTokenNorTheShippingDetails()
    {
        var notification = EventGridNotifications.From(FullOrderPlaced);

        Assert.DoesNotContain(Token, notification.DataJson);
        Assert.DoesNotContain("4242", notification.DataJson);
        Assert.DoesNotContain(RecipientName, notification.DataJson);
        Assert.DoesNotContain(Address, notification.DataJson);
        Assert.DoesNotContain("paymentMethod", notification.DataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("address", notification.DataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("recipient", notification.DataJson, StringComparison.OrdinalIgnoreCase);

        // Exactly the contract's fields, nothing else.
        var properties = JsonDocument.Parse(notification.DataJson).RootElement.EnumerateObject().Select(p => p.Name).Order();
        Assert.Equal(["customerId", "itemCount", "occurredAtUtc", "orderId", "requiresReview", "totalAmount"], properties);
    }

    [Fact]
    public void OrderPlaced_MapsToTheVersionedEnvelope_KeyedByTheIntegrationEventId()
    {
        var notification = EventGridNotifications.From(FullOrderPlaced);

        Assert.Equal(FullOrderPlaced.EventId, notification.EventId);
        Assert.Equal("MeshLoom.Orders.OrderPlaced.v1", notification.Type);
        Assert.Equal($"orders/{FullOrderPlaced.OrderId}", notification.Subject);
        Assert.Equal(FullOrderPlaced.OccurredAtUtc, notification.OccurredAtUtc);

        var data = JsonSerializer.Deserialize<OrderPlacedNotificationV1>(notification.DataJson, EventGridNotifications.SerializerOptions);
        Assert.Equal(
            new OrderPlacedNotificationV1(FullOrderPlaced.OrderId, "customer-1", 1234.50m, 2, true, FullOrderPlaced.OccurredAtUtc),
            data);
    }

    [Fact]
    public void OrderCancelled_MapsToItsOwnVersionedType()
    {
        var cancelled = new OrderCancelled(Guid.NewGuid(), DateTimeOffset.UtcNow, Guid.NewGuid(), "Customer request");

        var notification = EventGridNotifications.From(cancelled);

        Assert.Equal("MeshLoom.Orders.OrderCancelled.v1", notification.Type);
        Assert.Equal($"orders/{cancelled.OrderId}", notification.Subject);
        Assert.Equal(cancelled.EventId, notification.EventId);
    }

    [Fact]
    public async Task EventGridLeg_EnqueuesOnlyTheMinimizedNotification()
    {
        var writer = new FakeEventGridOutboxWriter();

        await new EventGridIntegrationEventBus(writer).PublishAsync(FullOrderPlaced);

        var enqueued = Assert.Single(writer.Enqueued);
        Assert.DoesNotContain(Token, enqueued.DataJson);
        Assert.DoesNotContain(Address, enqueued.DataJson);
    }
}
