using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Orders.Contracts;

namespace Orders.Api.Tests;

/// <summary>
/// Milestone 3a's payment/shipping fields: stored on the order, shipping echoed back, and the
/// payment token never returned to the caller in any form.
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class OrderPaymentAndShippingTests(OrdersApiFixture fixture)
{
    [Fact]
    public async Task PlacingAnOrder_StoresPaymentAndShipping_ButNeverReturnsTheToken()
    {
        var client = await fixture.CreateAuthorizedClientAsync();
        var request = new CreateOrderRequest(
            $"customer-{Guid.NewGuid():N}",
            [new CreateOrderLineItemRequest(Guid.NewGuid(), 1, 10m)],
            TestOrderData.PaymentMethodToken,
            TestOrderData.Shipping);

        var createResponse = await client.PostAsJsonAsync("/v1/orders", request);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var createBody = await createResponse.Content.ReadAsStringAsync();
        var created = await createResponse.Content.ReadFromJsonAsync<OrderResponse>();
        Assert.Equal(TestOrderData.Shipping, created!.Shipping);

        var getResponse = await client.GetAsync($"/v1/orders/{created.OrderId}");
        var getBody = await getResponse.Content.ReadAsStringAsync();

        foreach (var body in new[] { createBody, getBody })
        {
            Assert.DoesNotContain(TestOrderData.PaymentMethodToken, body);
            Assert.DoesNotContain("paymentMethodToken", body, StringComparison.OrdinalIgnoreCase);
        }

        var stored = await fixture.WithDbContextAsync(db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == created.OrderId));
        Assert.Equal(TestOrderData.PaymentMethodToken, stored.PaymentMethodToken);
        Assert.Equal(TestOrderData.Shipping.RecipientName, stored.RecipientName);
        Assert.Equal(TestOrderData.Shipping.Address, stored.ShippingAddress);
    }

    [Fact]
    public async Task PlacingAnOrder_WithoutPaymentOrShipping_Returns400()
    {
        var client = await fixture.CreateAuthorizedClientAsync();

        // A pre-Milestone 3a request body: the new fields are simply absent.
        var response = await client.PostAsJsonAsync("/v1/orders", new
        {
            customerId = "customer-1",
            items = new[] { new { productId = Guid.NewGuid(), quantity = 1, unitPrice = 10m } },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
