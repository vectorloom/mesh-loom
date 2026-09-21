using System.Net;
using System.Net.Http.Json;
using Azure.Messaging.ServiceBus;
using Orders.Contracts;

namespace Orders.Api.Tests;

/// <summary>
/// Proves the two-outbox design actually delivers end to end against real infrastructure:
/// POST /v1/orders persists the order and, via its two independent outboxes, a message lands on
/// the Service Bus emulator's order-placed-trigger queue (MassTransit's EF Core outbox) AND the
/// corresponding event reaches the Event Grid emulator's order-events topic (the hand-rolled
/// EventGridOutboxMessages table + EventGridOutboxDispatcher). Not a manual check --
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
            [new CreateOrderLineItemRequest(Guid.NewGuid(), 3, 25.00m)]);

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

        // Service Bus leg: a message lands on order-placed-trigger via MassTransit's outbox.
        await using var serviceBusClient = new ServiceBusClient(fixture.ServiceBusConnectionString);
        var receiver = serviceBusClient.CreateReceiver("order-placed-trigger");
        var message = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(30));
        Assert.NotNull(message);
        Assert.Contains(created.OrderId.ToString(), message!.Body.ToString());
        await receiver.CompleteMessageAsync(message);

        // Event Grid leg: EventGridOutboxDispatcher's next poll cycle delivers to the webhook.
        var cloudEvent = await fixture.WebhookReceiver.WaitForOrderEventAsync(created.OrderId, TimeSpan.FromSeconds(30));
        Assert.NotNull(cloudEvent);
        Assert.Equal("OrderPlaced", cloudEvent!.Type);
    }
}
