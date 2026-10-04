using System.Net;
using System.Net.Http.Json;
using Inventory.Contracts;
using Inventory.Domain;

namespace Inventory.Api.Tests;

/// <summary>
/// POST /v1/reservations/by-order/{orderId}/release (Milestone 4b): compensation keyed by OrderId
/// that leaves a tombstone, so a reservation request arriving after the order was compensated
/// (stuck, redelivered, resubmitted from a DLQ) never holds stock. Both orderings, and the two
/// racing, against a real SQL Server.
/// </summary>
[Collection(InventoryApiCollection.Name)]
public class ReservationTombstoneTests(InventoryApiFixture fixture)
{
    [Fact]
    public async Task ReleaseBeforeAnyReservation_RecordsATombstone_AndALaterReservationIsRefused()
    {
        var productId = await AddProductAsync(stock: 10);
        var orderId = Guid.NewGuid();
        var client = fixture.CreateInternalClient();

        var release = await client.PostAsync($"/v1/reservations/by-order/{orderId}/release", content: null);
        Assert.Equal(HttpStatusCode.OK, release.StatusCode);
        var tombstone = await release.Content.ReadFromJsonAsync<ReservationResult>();
        Assert.Equal(ReservationOutcome.AlreadyCancelled, tombstone!.Outcome);
        Assert.Empty(tombstone.Lines);

        var reserve = await client.PostAsJsonAsync("/v1/reservations", Request(orderId, productId, 3));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, reserve.StatusCode);
        var refused = await reserve.Content.ReadFromJsonAsync<ReservationResult>();
        Assert.Equal(ReservationOutcome.AlreadyCancelled, refused!.Outcome);
        Assert.Equal(tombstone.ReservationId, refused.ReservationId);
        Assert.Equal(10, await StockAsync(productId));
    }

    [Fact]
    public async Task ReleaseAfterAReservation_ReturnsTheStock_AndALaterReservationIsRefused()
    {
        var productId = await AddProductAsync(stock: 10);
        var orderId = Guid.NewGuid();
        var client = fixture.CreateInternalClient();
        (await client.PostAsJsonAsync("/v1/reservations", Request(orderId, productId, 3))).EnsureSuccessStatusCode();
        Assert.Equal(7, await StockAsync(productId));

        var released = await (await client.PostAsync($"/v1/reservations/by-order/{orderId}/release", content: null))
            .Content.ReadFromJsonAsync<ReservationResult>();
        Assert.Equal(ReservationOutcome.Released, released!.Outcome);
        Assert.Equal(10, await StockAsync(productId));

        var again = await client.PostAsJsonAsync("/v1/reservations", Request(orderId, productId, 3));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, again.StatusCode);
        Assert.Equal(ReservationOutcome.AlreadyCancelled, (await again.Content.ReadFromJsonAsync<ReservationResult>())!.Outcome);
        Assert.Equal(10, await StockAsync(productId));
    }

    [Fact]
    public async Task ReleaseByOrderTwice_IsIdempotent()
    {
        var orderId = Guid.NewGuid();
        var client = fixture.CreateInternalClient();

        var first = await (await client.PostAsync($"/v1/reservations/by-order/{orderId}/release", content: null)).Content.ReadFromJsonAsync<ReservationResult>();
        var second = await (await client.PostAsync($"/v1/reservations/by-order/{orderId}/release", content: null)).Content.ReadFromJsonAsync<ReservationResult>();

        Assert.Equal(first!.ReservationId, second!.ReservationId);
        Assert.Equal(1, await fixture.WithDbContextAsync(db => Task.FromResult(db.StockReservations.Count(r => r.OrderId == orderId))));
    }

    [Fact]
    public async Task ReserveAndReleaseRacing_ResolveToOneWinner_AndNothingStaysReserved()
    {
        // Twenty orders, each reserved and released at the same moment. Whichever wins the unique
        // index on OrderId, the order ends with no stock held, and a later reservation is refused.
        const int orders = 20;
        var productId = await AddProductAsync(stock: 1000);
        var client = fixture.CreateInternalClient();
        var orderIds = Enumerable.Range(0, orders).Select(_ => Guid.NewGuid()).ToList();

        var responses = await Task.WhenAll(orderIds.SelectMany(orderId => new[]
        {
            client.PostAsJsonAsync("/v1/reservations", Request(orderId, productId, 1)),
            client.PostAsync($"/v1/reservations/by-order/{orderId}/release", content: null),
        }));
        Assert.All(responses, response =>
            Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict, response.StatusCode.ToString()));

        // A 409 (a concurrency conflict on the product row) is retried, as the saga's worker would.
        foreach (var orderId in orderIds)
        {
            (await client.PostAsync($"/v1/reservations/by-order/{orderId}/release", content: null)).EnsureSuccessStatusCode();
        }

        Assert.Equal(1000, await StockAsync(productId));
        var statuses = await fixture.WithDbContextAsync(db => Task.FromResult(
            db.StockReservations.Where(r => orderIds.Contains(r.OrderId)).Select(r => r.Status).ToList()));
        Assert.Equal(orders, statuses.Count);
        Assert.All(statuses, status => Assert.Contains(status, new[] { ReservationStatus.Released, ReservationStatus.Cancelled }));

        foreach (var orderId in orderIds)
        {
            var late = await client.PostAsJsonAsync("/v1/reservations", Request(orderId, productId, 1));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, late.StatusCode);
        }

        Assert.Equal(1000, await StockAsync(productId));
    }

    [Fact]
    public async Task ReleaseByOrder_WithoutInternalApiKey_Is401_AndRecordsNothing()
    {
        var orderId = Guid.NewGuid();

        var response = await fixture.CreateClient().PostAsync($"/v1/reservations/by-order/{orderId}/release", content: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(await fixture.WithDbContextAsync(db => Task.FromResult(db.StockReservations.Any(r => r.OrderId == orderId))));
    }

    private static ReserveStockRequest Request(Guid orderId, Guid productId, int quantity) =>
        new(orderId, [new ReservationLineRequest(productId, quantity)]);

    private Task<int> StockAsync(Guid productId) =>
        fixture.WithDbContextAsync(db => Task.FromResult(db.Products.Single(p => p.Id == productId).StockLevel));

    private async Task<Guid> AddProductAsync(int stock)
    {
        var productId = Guid.NewGuid();
        await fixture.WithDbContextAsync(async db =>
        {
            db.Products.Add(new Product
            {
                Id = productId,
                Sku = $"TMB-{productId:N}"[..20],
                Name = "Tombstone Test Product",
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
