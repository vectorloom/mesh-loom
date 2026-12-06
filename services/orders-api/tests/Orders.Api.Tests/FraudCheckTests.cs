using System.Net;
using System.Net.Http.Json;
using MassTransit.EntityFrameworkCoreIntegration;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orders.Api.Orders;
using Orders.Contracts;
using Orders.Infrastructure;

namespace Orders.Api.Tests;

/// <summary>
/// The first-order high-value review rule end to end (Processing.Rules, wired into
/// CreateOrderCommandHandler): a flagged order is held as PendingReview and announced on Event
/// Grid but never enqueued for Service Bus, so fulfillment doesn't start. Default threshold
/// (1000) from appsettings.json.
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class FraudCheckTests(OrdersApiFixture fixture)
{
    private const decimal HighValue = 1500m;

    [Fact]
    public async Task FlaggedFirstOrder_Returns201AsPendingReview_WithAnEventGridOutboxRow()
    {
        var client = await fixture.CreateAuthorizedClientAsync();

        var response = await client.PostAsJsonAsync("/v1/orders", Request(NewCustomer(), HighValue));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<OrderResponse>();
        Assert.Equal("PendingReview", created!.Status);

        // The Event Grid outbox row is kept after dispatch (DispatchedAtUtc is set, not deleted),
        // so this assertion doesn't race the dispatcher.
        var orderId = created.OrderId.ToString();
        var eventGridRows = await fixture.WithDbContextAsync(db =>
            db.EventGridOutboxMessages.CountAsync(m => m.PayloadJson.Contains(orderId)));
        Assert.Equal(1, eventGridRows);
    }

    /// <summary>
    /// "No MassTransit outbox row" can't be asserted after an HTTP call: the bus-outbox delivery
    /// service deletes a row as soon as it's delivered, so an absent row could just mean
    /// "already sent". Instead the command runs through MediatR inside a transaction this test
    /// owns and rolls back: the rows the handler wrote are visible to the same DbContext but
    /// uncommitted, so the delivery service can't have taken them yet. A non-flagged control
    /// order in the same transaction proves the query would have found a row.
    /// </summary>
    [Fact]
    public async Task FlaggedOrder_WritesNoMassTransitOutboxRow_WhileANormalOrderDoes()
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
        var mediator = scope.ServiceProvider.GetRequiredService<ISender>();

        // Milestone 7c: EF Core refuses a user-initiated transaction under the app's retrying
        // execution strategy unless it runs inside the strategy, which then retries the whole unit.
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync();

            var flagged = (await mediator.Send(new CreateOrderCommand(Request(NewCustomer(), HighValue)))).Order;
            var normal = (await mediator.Send(new CreateOrderCommand(Request(NewCustomer(), 50m)))).Order;

            Assert.Equal("PendingReview", flagged.Status);
            Assert.Equal("Pending", normal.Status);
            Assert.Equal(0, await CountServiceBusOutboxRowsAsync(db, flagged.OrderId));
            Assert.Equal(1, await CountServiceBusOutboxRowsAsync(db, normal.OrderId));
            Assert.Equal(1, await db.EventGridOutboxMessages.CountAsync(m => m.PayloadJson.Contains(flagged.OrderId.ToString())));

            await transaction.RollbackAsync();
        });
    }

    [Fact]
    public async Task NormalOrder_StillReachesOrderPlacedTrigger()
    {
        var client = await fixture.CreateAuthorizedClientAsync();

        var response = await client.PostAsJsonAsync("/v1/orders", Request(NewCustomer(), 50m));
        var created = await response.Content.ReadFromJsonAsync<OrderResponse>();

        Assert.Equal("Pending", created!.Status);
        Assert.NotNull(await fixture.ReceiveFromOrderPlacedTriggerAsync(created.OrderId.ToString(), TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task SecondHighValueOrderFromSameCustomer_IsNotFlagged_AndStartsFulfillment()
    {
        var client = await fixture.CreateAuthorizedClientAsync();
        var customerId = NewCustomer();

        var first = await (await client.PostAsJsonAsync("/v1/orders", Request(customerId, HighValue)))
            .Content.ReadFromJsonAsync<OrderResponse>();
        var second = await (await client.PostAsJsonAsync("/v1/orders", Request(customerId, HighValue)))
            .Content.ReadFromJsonAsync<OrderResponse>();

        Assert.Equal("PendingReview", first!.Status);
        Assert.Equal("Pending", second!.Status);
        Assert.NotNull(await fixture.ReceiveFromOrderPlacedTriggerAsync(second.OrderId.ToString(), TimeSpan.FromSeconds(30)));
    }

    private static Task<int> CountServiceBusOutboxRowsAsync(OrdersDbContext db, Guid orderId)
    {
        var id = orderId.ToString();
        return db.Set<OutboxMessage>().CountAsync(m => m.Body.Contains(id));
    }

    private static string NewCustomer() => $"fraud-check-{Guid.NewGuid():N}";

    private CreateOrderRequest Request(string customerId, decimal total) => new(
        customerId,
        [fixture.Inventory.Line(total, 1)],
        TestOrderData.PaymentMethodToken,
        TestOrderData.Shipping);
}
