using System.Net.Http.Json;
using Inventory.Api.Reservations;
using Inventory.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Inventory.Api.Tests;

/// <summary>
/// Exercises the exact optimistic-concurrency scenario docs/coding-standards.md calls for
/// ("a conflicting concurrent update... throws DbUpdateConcurrencyException, which the Api
/// layer maps to 409 Conflict") against a real SQL Server (Testcontainers), by manufacturing
/// a deterministic stale read rather than racing real threads: two scopes load the same
/// reservation, one releases and commits, the other — still holding the pre-release
/// RowVersion — goes through the same ReservationService the HTTP endpoint uses.
/// </summary>
[Collection(InventoryApiCollection.Name)]
public class ReservationConcurrencyTests(InventoryApiFixture fixture)
{
    [Fact]
    public async Task ReleasingWithStaleRowVersion_ReturnsConflict_AndDoesNotDoubleRestoreStock()
    {
        var productId = Guid.NewGuid();
        var orderId = Guid.NewGuid();

        await fixture.WithDbContextAsync(async db =>
        {
            db.Products.Add(new Product
            {
                Id = productId,
                Sku = $"CONC-{productId:N}"[..20],
                Name = "Concurrency Test Product",
                Category = "Test",
                Subcategory = "Test",
                Price = 5m,
                StockLevel = 5,
            });
            return await db.SaveChangesAsync();
        });

        var client = fixture.CreateInternalClient();
        var reserveResponse = await client.PostAsJsonAsync(
            "/v1/reservations",
            new Inventory.Contracts.ReserveStockRequest(orderId, [new Inventory.Contracts.ReservationLineRequest(productId, 2)]));
        var reservation = await reserveResponse.Content.ReadFromJsonAsync<Inventory.Contracts.ReservationResult>();

        using var scopeA = fixture.Services.CreateScope();
        using var scopeB = fixture.Services.CreateScope();
        var dbA = scopeA.ServiceProvider.GetRequiredService<Inventory.Infrastructure.InventoryDbContext>();
        var dbB = scopeB.ServiceProvider.GetRequiredService<Inventory.Infrastructure.InventoryDbContext>();

        // Both "readers" load the reservation before either one writes.
        var serviceA = new ReservationService(dbA);
        var serviceB = new ReservationService(dbB);
        await dbA.StockReservations.SingleAsync(r => r.Id == reservation!.ReservationId);
        await dbB.StockReservations.SingleAsync(r => r.Id == reservation!.ReservationId);

        // Writer A releases first and commits — stock goes back to 5, RowVersion moves on.
        var outcomeA = await serviceA.ReleaseAsync(reservation!.ReservationId);
        Assert.IsType<ReleaseOutcome.Success>(outcomeA);

        // Writer B is still holding the pre-release RowVersion. Its save must be rejected,
        // not silently overwrite writer A's change (which would double-restore stock).
        var outcomeB = await serviceB.ReleaseAsync(reservation.ReservationId);
        Assert.IsType<ReleaseOutcome.Conflict>(outcomeB);

        var finalProduct = await fixture.WithDbContextAsync(db => db.Products.FindAsync(productId).AsTask());
        Assert.Equal(5, finalProduct!.StockLevel);
    }
}
