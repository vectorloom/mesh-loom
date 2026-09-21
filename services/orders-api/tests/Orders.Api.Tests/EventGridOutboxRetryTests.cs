using System.Net;
using System.Net.Http.Json;
using Azure.Messaging.ServiceBus;
using Orders.Contracts;

namespace Orders.Api.Tests;

/// <summary>
/// Proves the two outboxes are truly independent (docs/build-instructions.md, Milestone 2, "the
/// two outboxes are independent"): with the Event Grid emulator stopped, placing an order still
/// persists it and still delivers via the Service Bus leg promptly, while EventGridOutboxDispatcher
/// keeps the row undispatched and retries on its next poll cycle -- once the emulator comes back,
/// delivery succeeds exactly once, never duplicated, because DispatchedAtUtc is only ever set
/// after a successful send.
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class EventGridOutboxRetryTests(OrdersApiFixture fixture)
{
    [Fact]
    public async Task EventGridOutage_DoesNotAffectServiceBusLeg_AndRetriesUntilDeliveredExactlyOnce()
    {
        await fixture.StopEventGridAsync();

        try
        {
            var client = await fixture.CreateAuthorizedClientAsync();
            var request = new CreateOrderRequest(
                $"customer-{Guid.NewGuid():N}",
                [new CreateOrderLineItemRequest(Guid.NewGuid(), 1, 42.00m)]);

            var response = await client.PostAsJsonAsync("/v1/orders", request);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var created = await response.Content.ReadFromJsonAsync<OrderResponse>();
            Assert.NotNull(created);

            // The order is persisted regardless of Event Grid's availability.
            var getResponse = await client.GetAsync($"/v1/orders/{created!.OrderId}");
            Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);

            // The Service Bus leg is entirely unaffected by the Event Grid outage.
            await using var serviceBusClient = new ServiceBusClient(fixture.ServiceBusConnectionString);
            var receiver = serviceBusClient.CreateReceiver("order-placed-trigger");
            var message = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(30));
            Assert.NotNull(message);
            Assert.Contains(created.OrderId.ToString(), message!.Body.ToString());
            await receiver.CompleteMessageAsync(message);

            // Give the dispatcher a couple of failed poll cycles against the stopped emulator
            // before bringing it back -- this is the "failing" half of "failing/retrying".
            await Task.Delay(TimeSpan.FromSeconds(5));
            Assert.Equal(0, fixture.WebhookReceiver.CountReceivedForOrder(created.OrderId));

            await fixture.StartEventGridAsync();

            var cloudEvent = await fixture.WebhookReceiver.WaitForOrderEventAsync(created.OrderId, TimeSpan.FromSeconds(30));
            Assert.NotNull(cloudEvent);

            // No duplicate was ultimately delivered despite the retries.
            Assert.Equal(1, fixture.WebhookReceiver.CountReceivedForOrder(created.OrderId));
        }
        finally
        {
            await fixture.StartEventGridAsync();
        }
    }
}
