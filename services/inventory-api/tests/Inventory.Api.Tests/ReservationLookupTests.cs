using System.Net;
using System.Net.Http.Json;
using Inventory.Contracts;
using Inventory.Domain;

namespace Inventory.Api.Tests;

/// <summary>
/// GET /v1/reservations?orderId= (Milestone 4): the saga's release step finds a reservation by
/// OrderId with it, because POSTing a reservation to learn its id would create one for an order
/// that never reserved anything.
/// </summary>
[Collection(InventoryApiCollection.Name)]
public class ReservationLookupTests(InventoryApiFixture fixture)
{
    [Fact]
    public async Task Lookup_ReturnsTheOrdersReservation_InEveryStatus()
    {
        var productId = await AddProductAsync(stock: 10);
        var orderId = Guid.NewGuid();
        var client = fixture.CreateInternalClient();
        var reserved = await (await client.PostAsJsonAsync("/v1/reservations", new ReserveStockRequest(orderId, [new ReservationLineRequest(productId, 2)])))
            .Content.ReadFromJsonAsync<ReservationResult>();

        var found = await client.GetFromJsonAsync<ReservationResult>($"/v1/reservations?orderId={orderId}");
        Assert.Equal(reserved!.ReservationId, found!.ReservationId);
        Assert.Equal(ReservationOutcome.Reserved, found.Outcome);

        await client.PostAsync($"/v1/reservations/{reserved.ReservationId}/release", content: null);
        var afterRelease = await client.GetFromJsonAsync<ReservationResult>($"/v1/reservations?orderId={orderId}");
        Assert.Equal(ReservationOutcome.Released, afterRelease!.Outcome);
    }

    [Fact]
    public async Task Lookup_ForAnOrderThatNeverReserved_Is404_AndCreatesNothing()
    {
        var orderId = Guid.NewGuid();
        var client = fixture.CreateInternalClient();

        var response = await client.GetAsync($"/v1/reservations?orderId={orderId}");
        var again = await client.GetAsync($"/v1/reservations?orderId={orderId}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.False(await fixture.WithDbContextAsync(db => Task.FromResult(db.StockReservations.Any(r => r.OrderId == orderId))));
    }

    [Fact]
    public async Task Lookup_WithoutOrderId_Is400()
    {
        var response = await fixture.CreateInternalClient().GetAsync("/v1/reservations");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Lookup_WithoutInternalApiKey_Is401()
    {
        var response = await fixture.CreateClient().GetAsync($"/v1/reservations?orderId={Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private async Task<Guid> AddProductAsync(int stock)
    {
        var productId = Guid.NewGuid();
        await fixture.WithDbContextAsync(async db =>
        {
            db.Products.Add(new Product
            {
                Id = productId,
                Sku = $"LKP-{productId:N}"[..20],
                Name = "Lookup Test Product",
                Category = "Test",
                Subcategory = "Test",
                Price = 5m,
                StockLevel = stock,
            });
            return await db.SaveChangesAsync();
        });
        return productId;
    }
}
