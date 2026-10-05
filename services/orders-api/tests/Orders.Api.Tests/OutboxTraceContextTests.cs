using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using MeshLoom.Testing;
using Orders.Contracts;

namespace Orders.Api.Tests;

/// <summary>
/// Milestone 6 probe (docs/architecture.md section 2d): trace context survives MassTransit's EF
/// Core outbox. The send is captured inside the request ("outbox send"), and the delivery
/// service sends it later from a background loop, yet the delivered message's Diagnostic-Id
/// still carries the request's trace: MassTransit stores the context with the outbox row and
/// restores it when it delivers. So the saga's StartFulfillment (whose Service Bus trigger
/// restores its parent from Diagnostic-Id) continues the trace of the request that placed the
/// order, with no code of ours in between.
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class OutboxTraceContextTests(OrdersApiFixture fixture)
{
    [Fact]
    public async Task OrderPlaced_DeliveredThroughTheOutbox_CarriesThePlacingRequestsTrace()
    {
        using var listening = new ActivityCapture("MassTransit", "Microsoft.AspNetCore");
        var client = await fixture.CreateAuthorizedClientAsync();
        var requestTrace = ActivityTraceId.CreateRandom();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/orders")
        {
            Content = JsonContent.Create(new CreateOrderRequest(
                $"customer-{Guid.NewGuid():N}",
                [new CreateOrderLineItemRequest(Guid.NewGuid(), 1, 5m)],
                TestOrderData.PaymentMethodToken,
                TestOrderData.Shipping)),
        };
        request.Headers.Add("traceparent", $"00-{requestTrace}-{ActivitySpanId.CreateRandom()}-01");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<OrderResponse>();

        var message = await fixture.ReceiveFromOrderPlacedTriggerAsync(created!.OrderId.ToString(), TimeSpan.FromSeconds(30));
        Assert.NotNull(message);
        var diagnosticId = Assert.IsType<string>(message!.ApplicationProperties["Diagnostic-Id"]);
        Assert.Equal(requestTrace, ActivityContext.Parse(diagnosticId, null).TraceId);
    }
}
