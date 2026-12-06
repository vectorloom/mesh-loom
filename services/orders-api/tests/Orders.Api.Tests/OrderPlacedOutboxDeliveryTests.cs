using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Azure.Messaging;
using Microsoft.EntityFrameworkCore;
using Orders.Contracts;
using Orders.Infrastructure.Outbox;

namespace Orders.Api.Tests;

/// <summary>
/// Proves the two-outbox design actually delivers end to end against real infrastructure:
/// POST /v1/orders persists the order and, via its two independent outboxes, a message lands on
/// the Service Bus emulator's order-placed-trigger queue (MassTransit's EF Core outbox) AND the
/// corresponding CloudEvent reaches the Event Grid emulator's order-events namespace topic (the
/// hand-rolled EventGridOutboxMessages table + EventGridOutboxDispatcher), where both its pull
/// subscription and its push subscription get it. Not a manual check --
/// docs/coding-standards.md, "a milestone that only says 'confirm manually' isn't done".
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class OrderPlacedOutboxDeliveryTests(OrdersApiFixture fixture)
{
    [Fact]
    public async Task PlacingAnOrder_PersistsIt_AndDeliversViaBothOutboxes()
    {
        var client = await fixture.CreateAuthorizedClientAsync();

        var request = new CreateOrderRequest(
            $"customer-{Guid.NewGuid():N}",
            [fixture.Inventory.Line(25.00m, 3)],
            TestOrderData.PaymentMethodToken,
            TestOrderData.Shipping);

        var response = await client.PostAsJsonAsync("/v1/orders", request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = await response.Content.ReadFromJsonAsync<OrderResponse>();
        Assert.NotNull(created);
        Assert.Equal(75.00m, created!.TotalAmount);

        // The order is durably persisted.
        var getResponse = await client.GetAsync($"/v1/orders/{created.OrderId}");
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var fetched = await getResponse.Content.ReadFromJsonAsync<OrderResponse>();
        Assert.Equal(created.OrderId, fetched!.OrderId);

        // Service Bus leg: a message lands on order-placed-trigger via MassTransit's outbox, with
        // the shipping details the saga needs but, since Milestone 4b, never the payment token
        // (Workers.Payment fetches it just in time).
        var message = await fixture.ReceiveFromOrderPlacedTriggerAsync(created.OrderId.ToString(), TimeSpan.FromSeconds(30));
        Assert.NotNull(message);
        Assert.Contains(TestOrderData.Shipping.RecipientName, message!.Body.ToString());
        Assert.DoesNotContain(TestOrderData.PaymentMethodToken, message.Body.ToString());
        using (var envelope = JsonDocument.Parse(message.Body.ToString()))
        {
            // Milestone 7b: when the order was placed, for the ERP record's order date.
            Assert.Equal(created.CreatedAt, envelope.RootElement.GetProperty("message").GetProperty("orderedAtUtc").GetDateTimeOffset());
        }

        // Event Grid leg: EventGridOutboxDispatcher's next poll cycle publishes it to the namespace
        // topic. The push subscription (analytics' stand-in) gets it...
        var pushed = await fixture.WebhookReceiver.WaitForOrderEventAsync(created.OrderId, TimeSpan.FromSeconds(30));
        Assert.NotNull(pushed);

        // ...with the outbox row's EventId as its id, so subscribers can deduplicate.
        var outboxRow = await fixture.WithDbContextAsync(db =>
            db.EventGridOutboxMessages.SingleAsync(m => m.Subject == $"orders/{created.OrderId}"));
        Assert.Equal(outboxRow.EventId.ToString(), pushed!.Id);
        AssertIsTheMinimizedOrderPlacedCloudEvent(pushed, created.OrderId, request.CustomerId);

        // ...and so does the pull subscription Workers.Notification consumes: the same CloudEvent.
        var pulled = await fixture.ReceiveFromNotificationsAsync(pushed.Id, TimeSpan.FromSeconds(30));
        Assert.NotNull(pulled);
        AssertIsTheMinimizedOrderPlacedCloudEvent(pulled!, created.OrderId, request.CustomerId);

        // Data minimization holds at rest too: the outbox row never held the token or address.
        AssertCarriesNoPaymentOrShippingData(outboxRow.PayloadJson);
    }

    [Fact]
    public async Task UndispatchedPreMilestone3eRow_IsPublishedInTheMinimizedShape()
    {
        // A row as EventGridOutboxDbWriter wrote it before Milestone 3e: CLR type name, no
        // Subject, the full OrderPlaced (PascalCase, token and address included).
        var orderId = Guid.NewGuid();
        var legacy = new Integration.EventBus.Events.OrderPlaced(
            Guid.NewGuid(), DateTimeOffset.UtcNow, orderId, "legacy-customer", 10m,
            [new Integration.EventBus.Events.OrderPlacedLineItem(Guid.NewGuid(), 1, 10m)],
            TestOrderData.PaymentMethodToken, TestOrderData.Shipping.RecipientName, TestOrderData.Shipping.Address);
        await fixture.WithDbContextAsync(async db =>
        {
            db.EventGridOutboxMessages.Add(new EventGridOutboxMessage
            {
                EventId = legacy.EventId,
                EventType = "OrderPlaced",
                PayloadJson = JsonSerializer.Serialize(legacy),
                OccurredAtUtc = legacy.OccurredAtUtc,
            });
            return await db.SaveChangesAsync();
        });

        var pushed = await fixture.WebhookReceiver.WaitForOrderEventAsync(orderId, TimeSpan.FromSeconds(30));

        Assert.NotNull(pushed);
        Assert.Equal(legacy.EventId.ToString(), pushed!.Id);
        AssertIsTheMinimizedOrderPlacedCloudEvent(pushed, orderId, "legacy-customer");
    }

    private static void AssertIsTheMinimizedOrderPlacedCloudEvent(CloudEvent cloudEvent, Guid orderId, string customerId)
    {
        Assert.Equal("MeshLoom.Orders.OrderPlaced.v1", cloudEvent.Type);
        Assert.Equal("/services/orders-api", cloudEvent.Source);
        Assert.Equal($"orders/{orderId}", cloudEvent.Subject);
        Assert.Equal("application/json", cloudEvent.DataContentType);
        Assert.NotNull(cloudEvent.Time);

        var data = cloudEvent.Data!.ToString();
        AssertCarriesNoPaymentOrShippingData(data);
        var root = JsonDocument.Parse(data).RootElement;
        Assert.Equal(orderId, root.GetProperty("orderId").GetGuid());
        Assert.Equal(customerId, root.GetProperty("customerId").GetString());
        Assert.Equal(1, root.TryGetProperty("itemCount", out var itemCount) ? itemCount.GetInt32() : -1);
    }

    private static void AssertCarriesNoPaymentOrShippingData(string json)
    {
        Assert.DoesNotContain(TestOrderData.PaymentMethodToken, json);
        Assert.DoesNotContain(TestOrderData.Shipping.Address, json);
        Assert.DoesNotContain(TestOrderData.Shipping.RecipientName, json);
    }
}
