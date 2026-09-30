using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Orders.Contracts;
using Orders.Domain;

namespace Orders.Api.Tests;

/// <summary>
/// PUT /v1/internal/orders/{id}/status -- the endpoint the Processing-layer workers call as each
/// fulfillment step lands. Protected by the InternalService policy (X-Internal-Api-Key), with the
/// domain's transition table deciding what's legal.
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class InternalOrderStatusTests(OrdersApiFixture fixture)
{
    [Fact]
    public async Task LegalTransition_Returns200_WithUpdatedOrder()
    {
        var orderId = await SeedOrderAsync(OrderStatus.Pending);
        var client = fixture.CreateInternalClient();

        var response = await PutStatusAsync(client, orderId, "InventoryReserved");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<OrderResponse>();
        Assert.Equal("InventoryReserved", body!.Status);
        Assert.Equal(OrderStatus.InventoryReserved, await GetStatusAsync(orderId));
    }

    [Fact]
    public async Task UnknownOrder_Returns404()
    {
        var client = fixture.CreateInternalClient();

        var response = await PutStatusAsync(client, Guid.NewGuid(), "InventoryReserved");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task IllegalTransition_Returns422ProblemDetails_AndLeavesStatusUnchanged()
    {
        var orderId = await SeedOrderAsync(OrderStatus.Pending);
        var client = fixture.CreateInternalClient();

        var response = await PutStatusAsync(client, orderId, "Shipped");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(OrderStatus.Pending, await GetStatusAsync(orderId));
    }

    [Theory]
    [InlineData("NotAStatus")]
    [InlineData("3")]
    [InlineData("")]
    public async Task UnparseableStatus_Returns400(string status)
    {
        var orderId = await SeedOrderAsync(OrderStatus.Pending);
        var client = fixture.CreateInternalClient();

        var response = await PutStatusAsync(client, orderId, status);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task WithoutInternalApiKey_Returns401ProblemDetails()
    {
        var orderId = await SeedOrderAsync(OrderStatus.Pending);
        var client = fixture.CreateClient();

        var response = await PutStatusAsync(client, orderId, "InventoryReserved");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(OrderStatus.Pending, await GetStatusAsync(orderId));
    }

    [Fact]
    public async Task WithWrongInternalApiKey_Returns401()
    {
        var orderId = await SeedOrderAsync(OrderStatus.Pending);
        var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Add(BuildingBlocks.ServiceAuth.InternalServiceAuthDefaults.HeaderName, "not-the-key");

        var response = await PutStatusAsync(client, orderId, "InventoryReserved");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task PartnerBearerToken_IsNotEnough_Returns401()
    {
        var orderId = await SeedOrderAsync(OrderStatus.Pending);
        var client = await fixture.CreateAuthorizedClientAsync();

        var response = await PutStatusAsync(client, orderId, "InventoryReserved");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task SameTransitionTwice_Returns200Both_AndMakesOneEffectiveChange()
    {
        var orderId = await SeedOrderAsync(OrderStatus.Pending);
        var client = fixture.CreateInternalClient();

        var first = await PutStatusAsync(client, orderId, "InventoryReserved");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var rowVersionAfterFirst = await GetRowVersionAsync(orderId);

        // A redelivered worker message: must succeed, and must not write anything.
        var second = await PutStatusAsync(client, orderId, "InventoryReserved");
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        Assert.Equal(OrderStatus.InventoryReserved, await GetStatusAsync(orderId));
        Assert.Equal(rowVersionAfterFirst, await GetRowVersionAsync(orderId));
    }

    private static Task<HttpResponseMessage> PutStatusAsync(HttpClient client, Guid orderId, string status) =>
        client.PutAsJsonAsync($"/v1/internal/orders/{orderId}/status", new UpdateOrderStatusRequest(status, "test"));

    private async Task<Guid> SeedOrderAsync(OrderStatus status)
    {
        var orderId = Guid.NewGuid();
        await fixture.WithDbContextAsync(async db =>
        {
            db.Orders.Add(new Order
            {
                Id = orderId,
                CustomerId = "internal-status-test-customer",
                Status = status,
                CreatedAt = DateTimeOffset.UtcNow,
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
