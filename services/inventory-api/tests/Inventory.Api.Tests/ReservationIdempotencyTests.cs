using System.Net;
using System.Net.Http.Json;
using Inventory.Contracts;
using Inventory.Domain;

namespace Inventory.Api.Tests;

/// <summary>
/// POST /v1/reservations is keyed by OrderId (docs/coding-standards.md, "Idempotent
/// consumers"): calling it twice for the same order must return the original reservation
/// instead of reserving stock a second time.
/// </summary>
[Collection(InventoryApiCollection.Name)]
public class ReservationIdempotencyTests(InventoryApiFixture fixture)
{
    [Fact]
    public async Task ReservingTwiceWithSameOrderId_ReturnsSameReservation_AndDecrementsStockOnce()
    {
        var productId = Guid.NewGuid();
        var orderId = Guid.NewGuid();

        await fixture.WithDbContextAsync(async db =>
        {
            db.Products.Add(new Product
            {
                Id = productId,
                Sku = $"IDEM-{productId:N}"[..20],
                Name = "Idempotency Test Product",
                Category = "Test",
                Subcategory = "Test",
                Price = 5m,
                StockLevel = 10,
            });
            return await db.SaveChangesAsync();
        });

        var client = fixture.CreateInternalClient();
        var request = new ReserveStockRequest(orderId, [new ReservationLineRequest(productId, 3)]);

        var firstResponse = await client.PostAsJsonAsync("/v1/reservations", request);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        var first = await firstResponse.Content.ReadFromJsonAsync<ReservationResult>();

        var secondResponse = await client.PostAsJsonAsync("/v1/reservations", request);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        var second = await secondResponse.Content.ReadFromJsonAsync<ReservationResult>();

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(first!.ReservationId, second!.ReservationId);
        Assert.Equal(ReservationOutcome.Reserved, second.Outcome);

        var finalStock = await fixture.WithDbContextAsync(db => db.Products.FindAsync(productId).AsTask());
        Assert.Equal(7, finalStock!.StockLevel); // 10 - 3, not 10 - 3 - 3
    }

    [Fact]
    public async Task ReservingWithInsufficientStock_ReplaysSameOutcome_OnRetry()
    {
        var productId = Guid.NewGuid();
        var orderId = Guid.NewGuid();

        await fixture.WithDbContextAsync(async db =>
        {
            db.Products.Add(new Product
            {
                Id = productId,
                Sku = $"LOW-{productId:N}"[..20],
                Name = "Low Stock Test Product",
                Category = "Test",
                Subcategory = "Test",
                Price = 5m,
                StockLevel = 1,
            });
            return await db.SaveChangesAsync();
        });

        var client = fixture.CreateInternalClient();
        var request = new ReserveStockRequest(orderId, [new ReservationLineRequest(productId, 5)]);

        var firstResponse = await client.PostAsJsonAsync("/v1/reservations", request);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, firstResponse.StatusCode);

        // Restocking between calls must not change the replayed outcome: the same OrderId
        // always replays what actually happened the first time.
        await fixture.WithDbContextAsync(async db =>
        {
            var product = await db.Products.FindAsync(productId);
            product!.StockLevel = 100;
            return await db.SaveChangesAsync();
        });

        var secondResponse = await client.PostAsJsonAsync("/v1/reservations", request);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, secondResponse.StatusCode);
    }

    [Fact]
    public async Task ReleasingAlreadyReleasedReservation_IsANoOp()
    {
        var productId = Guid.NewGuid();
        var orderId = Guid.NewGuid();

        await fixture.WithDbContextAsync(async db =>
        {
            db.Products.Add(new Product
            {
                Id = productId,
                Sku = $"REL-{productId:N}"[..20],
                Name = "Release Test Product",
                Category = "Test",
                Subcategory = "Test",
                Price = 5m,
                StockLevel = 10,
            });
            return await db.SaveChangesAsync();
        });

        var client = fixture.CreateInternalClient();
        var reserveResponse = await client.PostAsJsonAsync("/v1/reservations", new ReserveStockRequest(orderId, [new ReservationLineRequest(productId, 4)]));
        var reservation = await reserveResponse.Content.ReadFromJsonAsync<ReservationResult>();

        var firstRelease = await client.PostAsync($"/v1/reservations/{reservation!.ReservationId}/release", content: null);
        Assert.Equal(HttpStatusCode.OK, firstRelease.StatusCode);

        var secondRelease = await client.PostAsync($"/v1/reservations/{reservation.ReservationId}/release", content: null);
        Assert.Equal(HttpStatusCode.OK, secondRelease.StatusCode);

        var finalStock = await fixture.WithDbContextAsync(db => db.Products.FindAsync(productId).AsTask());
        Assert.Equal(10, finalStock!.StockLevel); // restored once, not double-restored
    }
}
