using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MassTransit.EntityFrameworkCoreIntegration;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orders.Api.Orders;
using Orders.Contracts;
using Orders.Domain;
using Orders.Infrastructure;

namespace Orders.Api.Tests;

/// <summary>
/// POST /v1/internal/orders/{id}/approve and /reject (Milestone 4): releasing an order the fraud
/// check held as PendingReview. Approval publishes OrderPlaced (RequiresReview = false) through
/// the outbox, which is what starts the fulfillment saga; rejection fails the order.
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class ReviewOrderTests(OrdersApiFixture fixture)
{
    private const decimal HighValue = 1500m;

    [Fact]
    public async Task Approve_MovesPendingReviewToPending_AndOrderPlacedReachesOrderPlacedTrigger()
    {
        var flagged = await PlaceFlaggedOrderAsync();
        var client = fixture.CreateInternalClient();

        var response = await client.PostAsJsonAsync($"/v1/internal/orders/{flagged.OrderId}/approve", new ReviewDecisionRequest("Verified with the customer."));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Pending", (await response.Content.ReadFromJsonAsync<OrderResponse>())!.Status);
        Assert.Equal(OrderStatus.Pending, await GetStatusAsync(flagged.OrderId));

        var message = await fixture.ReceiveFromOrderPlacedTriggerAsync(flagged.OrderId.ToString(), TimeSpan.FromSeconds(30));
        Assert.NotNull(message);
        using var envelope = JsonDocument.Parse(message!.Body.ToString());
        var orderPlaced = envelope.RootElement.GetProperty("message");
        Assert.Equal(flagged.OrderId, orderPlaced.GetProperty("orderId").GetGuid());
        Assert.False(orderPlaced.GetProperty("requiresReview").GetBoolean());
        Assert.DoesNotContain(TestOrderData.PaymentMethodToken, message.Body.ToString()); // fetched just in time (Milestone 4b)

        // Milestone 7b: the order's own date (the ERP record's order date), not the approval's.
        Assert.Equal(flagged.CreatedAt, orderPlaced.GetProperty("orderedAtUtc").GetDateTimeOffset());
        Assert.True(orderPlaced.GetProperty("occurredAtUtc").GetDateTimeOffset() > flagged.CreatedAt);

        // Event Grid announces it too: "under review" at creation, "received" on approval.
        var id = flagged.OrderId.ToString();
        Assert.Equal(2, await fixture.WithDbContextAsync(db => db.EventGridOutboxMessages.CountAsync(m => m.PayloadJson.Contains(id))));
    }

    /// <summary>
    /// As in FraudCheckTests, "how many MassTransit outbox rows" is asserted inside a transaction
    /// the test owns and rolls back, so the bus-outbox delivery service can't have taken them yet.
    /// </summary>
    [Fact]
    public async Task ApproveTwice_PublishesOnce_AndRejectPublishesNothing()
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

            var approved = (await mediator.Send(new CreateOrderCommand(Request(NewCustomer())))).Order;
            var rejected = (await mediator.Send(new CreateOrderCommand(Request(NewCustomer())))).Order;
            Assert.Equal("PendingReview", approved.Status);
            Assert.Equal("PendingReview", rejected.Status);

            Assert.Equal("Pending", (await mediator.Send(new ReviewOrderCommand(approved.OrderId, ReviewDecision.Approve, null)))!.Status);
            Assert.Equal("Pending", (await mediator.Send(new ReviewOrderCommand(approved.OrderId, ReviewDecision.Approve, null)))!.Status);
            Assert.Equal("Failed", (await mediator.Send(new ReviewOrderCommand(rejected.OrderId, ReviewDecision.Reject, "Card reported stolen.")))!.Status);
            Assert.Equal("Failed", (await mediator.Send(new ReviewOrderCommand(rejected.OrderId, ReviewDecision.Reject, null)))!.Status);

            Assert.Equal(1, await CountServiceBusOutboxRowsAsync(db, approved.OrderId));
            Assert.Equal(0, await CountServiceBusOutboxRowsAsync(db, rejected.OrderId));

            await transaction.RollbackAsync();
        });
    }

    [Fact]
    public async Task Reject_MovesPendingReviewToFailed()
    {
        var flagged = await PlaceFlaggedOrderAsync();

        var response = await fixture.CreateInternalClient().PostAsync($"/v1/internal/orders/{flagged.OrderId}/reject", content: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(OrderStatus.Failed, await GetStatusAsync(flagged.OrderId));
    }

    [Theory]
    [InlineData("approve", OrderStatus.InventoryReserved)]
    [InlineData("approve", OrderStatus.Failed)]
    [InlineData("reject", OrderStatus.Pending)]
    [InlineData("reject", OrderStatus.Completed)]
    public async Task ReviewingAnOrderThatIsNotUnderReview_Returns422_AndChangesNothing(string decision, OrderStatus status)
    {
        var orderId = await SeedOrderAsync(status);

        var response = await fixture.CreateInternalClient().PostAsync($"/v1/internal/orders/{orderId}/{decision}", content: null);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(status, await GetStatusAsync(orderId));
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    public async Task UnknownOrder_Returns404(string decision)
    {
        var response = await fixture.CreateInternalClient().PostAsync($"/v1/internal/orders/{Guid.NewGuid()}/{decision}", content: null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    public async Task WithoutInternalApiKey_Returns401_AndChangesNothing(string decision)
    {
        var orderId = await SeedOrderAsync(OrderStatus.PendingReview);

        var response = await fixture.CreateClient().PostAsync($"/v1/internal/orders/{orderId}/{decision}", content: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(OrderStatus.PendingReview, await GetStatusAsync(orderId));
    }

    [Fact]
    public async Task OverlongReason_Returns400()
    {
        var orderId = await SeedOrderAsync(OrderStatus.PendingReview);

        var response = await fixture.CreateInternalClient().PostAsJsonAsync(
            $"/v1/internal/orders/{orderId}/approve",
            new ReviewDecisionRequest(new string('x', UpdateOrderStatusCommandValidator.ReasonMaxLength + 1)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(OrderStatus.PendingReview, await GetStatusAsync(orderId));
    }

    private async Task<OrderResponse> PlaceFlaggedOrderAsync()
    {
        var client = await fixture.CreateAuthorizedClientAsync();
        var created = await (await client.PostAsJsonAsync("/v1/orders", Request(NewCustomer())))
            .Content.ReadFromJsonAsync<OrderResponse>();
        Assert.Equal("PendingReview", created!.Status);
        return created;
    }

    private async Task<Guid> SeedOrderAsync(OrderStatus status)
    {
        var orderId = Guid.NewGuid();
        await fixture.WithDbContextAsync(async db =>
        {
            db.Orders.Add(new Order
            {
                Id = orderId,
                CustomerId = "review-test-customer",
                Status = status,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            return await db.SaveChangesAsync();
        });
        return orderId;
    }

    private Task<OrderStatus> GetStatusAsync(Guid orderId) =>
        fixture.WithDbContextAsync(db => db.Orders.Where(o => o.Id == orderId).Select(o => o.Status).SingleAsync());

    private static Task<int> CountServiceBusOutboxRowsAsync(OrdersDbContext db, Guid orderId)
    {
        var id = orderId.ToString();
        return db.Set<OutboxMessage>().CountAsync(m => m.Body.Contains(id));
    }

    private static string NewCustomer() => $"review-{Guid.NewGuid():N}";

    private CreateOrderRequest Request(string customerId) => new(
        customerId,
        [fixture.Inventory.Line(HighValue, 1)],
        TestOrderData.PaymentMethodToken,
        TestOrderData.Shipping);
}
