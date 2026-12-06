using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shipping.Api.Shipments;
using Shipping.Contracts;
using Shipping.Domain;
using Shipping.Infrastructure;

namespace Shipping.Api.Tests;

/// <summary>
/// Milestone 7c part 2: ShipmentService.CreateAsync treats only a duplicate key on the OrderId
/// index as the "two first-time creates raced" case, and replays the winner; any other
/// DbUpdateException is a real error and propagates. Both run the service against the app's own
/// ShippingDbContext options (SQL Server, the deadlock-only strategy) on the Testcontainers database.
/// </summary>
[Collection(ShippingApiCollection.Name)]
public class ShipmentCreateRaceTests(ShippingApiFixture fixture)
{
    /// <summary>The losing insert, made deterministic: the winner is planted after CreateAsync's
    /// lookup found nothing and just before its own insert is saved.</summary>
    [Fact]
    public async Task ALosingInsert_OnTheOrderIdIndex_ReplaysTheWinner()
    {
        var orderId = Guid.NewGuid();
        var winner = new Shipment
        {
            Id = Guid.NewGuid(),
            OrderId = orderId,
            RecipientName = "Winner",
            Address = "1 First Street",
            Status = ShipmentStatus.Created,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        var plantWinner = new BeforeSave(() => fixture.WithDbContextAsync(db =>
        {
            db.Shipments.Add(winner);
            return db.SaveChangesAsync();
        }));

        var result = await CreateWithAsync(plantWinner, new CreateShipmentRequest(orderId, "Loser", "2 Second Street"));

        Assert.True(plantWinner.Fired);
        Assert.Equal(winner.Id, result.Id);
        Assert.Equal("Winner", result.RecipientName);
        Assert.Equal(1, await fixture.WithDbContextAsync(db => db.Shipments.CountAsync(s => s.OrderId == orderId)));
    }

    /// <summary>A recipient name longer than its column (the API's validator would refuse it; the
    /// service is called directly here) fails the insert with SQL Server 2628, not a duplicate key.
    /// Before 7c the catch took any DbUpdateException for the race and then failed to find a winner
    /// ("Sequence contains no elements"); now the real error reaches the caller.</summary>
    [Fact]
    public async Task AnotherDbUpdateException_IsNotSwallowed()
    {
        var orderId = Guid.NewGuid();

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() =>
            CreateWithAsync(interceptor: null, new CreateShipmentRequest(orderId, new string('n', 201), "1 Long Name Road")));

        Assert.Equal(2628, Assert.IsType<SqlException>(exception.InnerException).Number);
        Assert.Equal(0, await fixture.WithDbContextAsync(db => db.Shipments.CountAsync(s => s.OrderId == orderId)));
    }

    private async Task<ShipmentResponse> CreateWithAsync(IInterceptor? interceptor, CreateShipmentRequest request)
    {
        using var scope = fixture.Services.CreateScope();
        var appOptions = scope.ServiceProvider.GetRequiredService<DbContextOptions<ShippingDbContext>>();
        var builder = new DbContextOptionsBuilder<ShippingDbContext>(appOptions);
        if (interceptor is not null)
        {
            builder.AddInterceptors(interceptor);
        }

        await using var db = new ShippingDbContext(builder.Options);
        return await new ShipmentService(db).CreateAsync(request);
    }

    /// <summary>Runs an action once, as the first SaveChanges starts (after the lookup).</summary>
    private sealed class BeforeSave(Func<Task> action) : SaveChangesInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Fired)
            {
                Fired = true;
                await action();
            }

            return result;
        }
    }
}
