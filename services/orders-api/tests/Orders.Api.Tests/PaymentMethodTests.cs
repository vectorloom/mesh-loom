using System.Net;
using System.Net.Http.Json;
using Orders.Contracts;
using Orders.Domain;

namespace Orders.Api.Tests;

/// <summary>
/// GET /v1/internal/orders/{id}/payment-method (Milestone 4b): the only place the payment token
/// leaves OrdersDb, for Workers.Payment's just-in-time fetch.
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class PaymentMethodTests(OrdersApiFixture fixture)
{
    [Fact]
    public async Task WithTheInternalKey_ReturnsTheOrdersToken()
    {
        var orderId = await SeedOrderAsync(TestOrderData.PaymentMethodToken);

        var response = await fixture.CreateInternalClient().GetAsync($"/v1/internal/orders/{orderId}/payment-method");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new PaymentMethodResponse(orderId, TestOrderData.PaymentMethodToken), await response.Content.ReadFromJsonAsync<PaymentMethodResponse>());
    }

    [Fact]
    public async Task WithoutTheInternalKey_Is401_EvenWithAPartnerToken()
    {
        var orderId = await SeedOrderAsync(TestOrderData.PaymentMethodToken);

        var anonymous = await fixture.CreateClient().GetAsync($"/v1/internal/orders/{orderId}/payment-method");
        var partner = await (await fixture.CreateAuthorizedClientAsync()).GetAsync($"/v1/internal/orders/{orderId}/payment-method");

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, partner.StatusCode);
        Assert.DoesNotContain(TestOrderData.PaymentMethodToken, await anonymous.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task UnknownOrder_Is404()
    {
        var response = await fixture.CreateInternalClient().GetAsync($"/v1/internal/orders/{Guid.NewGuid()}/payment-method");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task OrderWithoutAToken_Is404()
    {
        var orderId = await SeedOrderAsync(token: null);

        var response = await fixture.CreateInternalClient().GetAsync($"/v1/internal/orders/{orderId}/payment-method");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public void ToString_MasksTheToken()
    {
        var text = new PaymentMethodResponse(Guid.NewGuid(), TestOrderData.PaymentMethodToken).ToString();

        Assert.DoesNotContain(TestOrderData.PaymentMethodToken, text);
        Assert.Contains(TestOrderData.PaymentMethodToken[^4..], text);
    }

    private async Task<Guid> SeedOrderAsync(string? token)
    {
        var orderId = Guid.NewGuid();
        await fixture.WithDbContextAsync(async db =>
        {
            db.Orders.Add(new Order
            {
                Id = orderId,
                CustomerId = "payment-method-test-customer",
                Status = OrderStatus.Pending,
                CreatedAt = DateTimeOffset.UtcNow,
                PaymentMethodToken = token,
            });
            return await db.SaveChangesAsync();
        });
        return orderId;
    }
}
