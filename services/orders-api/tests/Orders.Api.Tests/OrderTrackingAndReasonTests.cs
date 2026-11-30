using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Orders.Api.Orders;
using Orders.Contracts;
using Orders.Domain;

namespace Orders.Api.Tests;

/// <summary>
/// Milestone 5, for the Storefront: the tracking number the saga sends with Shipped, the
/// customer-safe StatusReason a Failed or Compensated order explains itself with, and
/// GET /v1/orders?customerId= for "my orders".
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class OrderTrackingAndReasonTests(OrdersApiFixture fixture)
{
    [Fact]
    public async Task Shipped_WithATrackingNumber_PersistsIt_AndTheOrderReturnsIt()
    {
        var orderId = await SeedOrderAsync(OrderStatus.PaymentCharged);
        var internalClient = fixture.CreateInternalClient();

        var response = await internalClient.PutAsJsonAsync(
            $"/v1/internal/orders/{orderId}/status",
            new UpdateOrderStatusRequest("Shipped", "Tracking number FSC123.", TrackingNumber: "FSC123"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("FSC123", (await response.Content.ReadFromJsonAsync<OrderResponse>())!.TrackingNumber);

        // Kept through Completed, and visible to the partner read.
        await internalClient.PutAsJsonAsync($"/v1/internal/orders/{orderId}/status", new UpdateOrderStatusRequest("Completed", null));
        var partner = await fixture.CreateAuthorizedClientAsync();
        var order = await partner.GetFromJsonAsync<OrderResponse>($"/v1/orders/{orderId}");
        Assert.Equal("Completed", order!.Status);
        Assert.Equal("FSC123", order.TrackingNumber);
        Assert.Null(order.StatusReason);
    }

    [Fact]
    public async Task ShippedTwice_WithTheSameTrackingNumber_WritesNothingTheSecondTime()
    {
        var orderId = await SeedOrderAsync(OrderStatus.PaymentCharged);
        var client = fixture.CreateInternalClient();
        var request = new UpdateOrderStatusRequest("Shipped", null, TrackingNumber: "FSC999");

        await client.PutAsJsonAsync($"/v1/internal/orders/{orderId}/status", request);
        var rowVersion = await GetRowVersionAsync(orderId);
        var again = await client.PutAsJsonAsync($"/v1/internal/orders/{orderId}/status", request);

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(rowVersion, await GetRowVersionAsync(orderId));
    }

    [Fact]
    public async Task ATrackingNumber_WithAnyOtherStatus_Is400()
    {
        var orderId = await SeedOrderAsync(OrderStatus.Pending);

        var response = await fixture.CreateInternalClient().PutAsJsonAsync(
            $"/v1/internal/orders/{orderId}/status",
            new UpdateOrderStatusRequest("InventoryReserved", null, TrackingNumber: "FSC1"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(OrderStatus.Pending, await GetStatusAsync(orderId));
    }

    [Theory]
    [InlineData(OrderStatusReasonCodes.PaymentDeclined, "Compensated", "Your payment was declined.")]
    [InlineData(OrderStatusReasonCodes.ShippingUnavailable, "Compensated", "We couldn't arrange shipping for your order.")]
    [InlineData(OrderStatusReasonCodes.TimedOut, "Compensated", "We couldn't process your order in time.")]
    [InlineData(OrderStatusReasonCodes.ProcessingError, "Failed", "Something went wrong while processing your order.")]
    public async Task AReasonCode_BecomesTheCustomerSafeText_NeverTheInternalReason(string code, string status, string expected)
    {
        var orderId = await SeedOrderAsync(OrderStatus.InventoryReserved);
        const string internalReason = "Amount 5225.00 USD exceeds the gateway's 5000.00 USD limit. at FakePaymentGateway.Charge()";

        var response = await fixture.CreateInternalClient().PutAsJsonAsync(
            $"/v1/internal/orders/{orderId}/status",
            new UpdateOrderStatusRequest(status, internalReason, StatusReasonCode: code));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await (await (await fixture.CreateAuthorizedClientAsync()).GetAsync($"/v1/orders/{orderId}")).Content.ReadAsStringAsync();
        var order = System.Text.Json.JsonSerializer.Deserialize<OrderResponse>(body, System.Text.Json.JsonSerializerOptions.Web);
        Assert.Equal(expected, order!.StatusReason);
        Assert.DoesNotContain("5225", body);
        Assert.DoesNotContain("FakePaymentGateway", body);
    }

    [Fact]
    public async Task InsufficientStock_FromPending_ExplainsTheFailure()
    {
        var orderId = await SeedOrderAsync(OrderStatus.Pending);

        var response = await fixture.CreateInternalClient().PutAsJsonAsync(
            $"/v1/internal/orders/{orderId}/status",
            new UpdateOrderStatusRequest("Failed", "Insufficient stock for one or more lines.", StatusReasonCode: OrderStatusReasonCodes.InsufficientStock));

        var order = await response.Content.ReadFromJsonAsync<OrderResponse>();
        Assert.Equal("Failed", order!.Status);
        Assert.Equal("Some items in your order are out of stock.", order.StatusReason);
    }

    [Fact]
    public async Task AnUnknownReasonCode_Is400()
    {
        var orderId = await SeedOrderAsync(OrderStatus.Pending);

        var response = await fixture.CreateInternalClient().PutAsJsonAsync(
            $"/v1/internal/orders/{orderId}/status",
            new UpdateOrderStatusRequest("Failed", null, StatusReasonCode: "Your card number 4242 was wrong"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ARejectedReview_ExplainsItself()
    {
        var orderId = await SeedOrderAsync(OrderStatus.PendingReview);

        var response = await fixture.CreateInternalClient().PostAsJsonAsync($"/v1/internal/orders/{orderId}/reject", new ReviewDecisionRequest("Card reported stolen."));

        var order = await response.Content.ReadFromJsonAsync<OrderResponse>();
        Assert.Equal("Failed", order!.Status);
        Assert.Equal("Your order didn't pass our review.", order.StatusReason);
    }

    [Fact]
    public void EveryReasonCode_HasCustomerText()
    {
        Assert.All(OrderStatusReasonCodes.All, code => Assert.False(string.IsNullOrWhiteSpace(OrderMapping.StatusReasonText(code))));
    }

    [Fact]
    public async Task ListByCustomer_ReturnsOnlyThatCustomersOrders_NewestFirst_Paged()
    {
        var customer = $"list-{Guid.NewGuid():N}";
        var older = await SeedOrderAsync(OrderStatus.Completed, customer, DateTimeOffset.UtcNow.AddMinutes(-10));
        var newer = await SeedOrderAsync(OrderStatus.Pending, customer, DateTimeOffset.UtcNow);
        await SeedOrderAsync(OrderStatus.Pending, $"someone-else-{Guid.NewGuid():N}", DateTimeOffset.UtcNow);
        var client = await fixture.CreateAuthorizedClientAsync();

        var all = await client.GetFromJsonAsync<OrderListResponse>($"/v1/orders?customerId={customer}");
        var second = await client.GetFromJsonAsync<OrderListResponse>($"/v1/orders?customerId={customer}&skip=1&take=1");

        Assert.Equal(2, all!.TotalCount);
        Assert.Equal([newer, older], all.Items.Select(o => o.OrderId));
        Assert.Equal(older, Assert.Single(second!.Items).OrderId);
    }

    [Theory]
    [InlineData("/v1/orders")]
    [InlineData("/v1/orders?customerId=x&take=500")]
    [InlineData("/v1/orders?customerId=x&skip=-1")]
    public async Task ListByCustomer_WithoutACustomerOrWithBadPaging_Is400(string url)
    {
        var response = await (await fixture.CreateAuthorizedClientAsync()).GetAsync(url);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ListByCustomer_WithoutAPartnerToken_Is401()
    {
        var response = await fixture.CreateClient().GetAsync("/v1/orders?customerId=x");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private async Task<Guid> SeedOrderAsync(OrderStatus status, string? customerId = null, DateTimeOffset? createdAt = null)
    {
        var orderId = Guid.NewGuid();
        await fixture.WithDbContextAsync(async db =>
        {
            db.Orders.Add(new Order
            {
                Id = orderId,
                CustomerId = customerId ?? "tracking-test-customer",
                // Milestone 6b: read back through the partner endpoints, which return only the
                // creating client's orders.
                CreatedByClientId = OrdersApiFixture.PartnerClientId,
                Status = status,
                CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
            });
            return await db.SaveChangesAsync();
        });
        return orderId;
    }

    private Task<OrderStatus> GetStatusAsync(Guid orderId) =>
        fixture.WithDbContextAsync(db => db.Orders.AsNoTracking().Where(o => o.Id == orderId).Select(o => o.Status).SingleAsync());

    private Task<byte[]> GetRowVersionAsync(Guid orderId) =>
        fixture.WithDbContextAsync(db => db.Orders.AsNoTracking().Where(o => o.Id == orderId).Select(o => o.RowVersion).SingleAsync());
}
