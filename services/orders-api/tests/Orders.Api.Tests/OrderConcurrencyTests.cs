using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orders.Domain;
using Orders.Infrastructure;

namespace Orders.Api.Tests;

/// <summary>
/// Exercises the optimistic-concurrency scenario docs/coding-standards.md calls for ("a
/// conflicting concurrent update... throws DbUpdateConcurrencyException, which the Api layer
/// maps to 409 Conflict") against a real SQL Server (Testcontainers), mirroring
/// Inventory.Api.Tests' ReservationConcurrencyTests pattern: two scopes load the same Order,
/// one updates and commits, the other -- still holding the pre-update RowVersion -- must be
/// rejected rather than silently overwriting the first writer's change.
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class OrderConcurrencyTests(OrdersApiFixture fixture)
{
    [Fact]
    public async Task ConcurrentStatusUpdates_SecondWriterThrows_AndFirstWritersChangeWins()
    {
        var orderId = Guid.NewGuid();

        await fixture.WithDbContextAsync(async db =>
        {
            db.Orders.Add(new Order
            {
                Id = orderId,
                CustomerId = "concurrency-test-customer",
                Status = OrderStatus.Pending,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            return await db.SaveChangesAsync();
        });

        using var scopeA = fixture.Services.CreateScope();
        using var scopeB = fixture.Services.CreateScope();
        var dbA = scopeA.ServiceProvider.GetRequiredService<OrdersDbContext>();
        var dbB = scopeB.ServiceProvider.GetRequiredService<OrdersDbContext>();

        // Both "readers" load the order before either one writes.
        var orderA = await dbA.Orders.SingleAsync(o => o.Id == orderId);
        var orderB = await dbB.Orders.SingleAsync(o => o.Id == orderId);

        orderA.TransitionTo(OrderStatus.InventoryReserved);
        await dbA.SaveChangesAsync();

        orderB.TransitionTo(OrderStatus.Failed);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => dbB.SaveChangesAsync());

        var finalStatus = await fixture.WithDbContextAsync(async db =>
        {
            var order = await db.Orders.SingleAsync(o => o.Id == orderId);
            return order.Status;
        });
        Assert.Equal(OrderStatus.InventoryReserved, finalStatus);
    }
}
