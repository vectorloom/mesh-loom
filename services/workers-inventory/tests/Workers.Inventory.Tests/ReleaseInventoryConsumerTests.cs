using System.Net;
using Integration.EventBus.Commands;
using Integration.EventBus.Replies;
using Inventory.Contracts;
using MeshLoom.Testing.Workers;
using Workers.Inventory.Consumers;

namespace Workers.Inventory.Tests;

/// <summary>
/// ReleaseInventoryConsumer, the saga's inventory compensation (Milestone 4): keyed by OrderId
/// through GET /v1/reservations?orderId=, never by re-POSTing a reservation, and a successful
/// no-op when there's nothing to release.
/// </summary>
public class ReleaseInventoryConsumerTests
{
    [Fact]
    public async Task HeldReservation_IsLookedUpByOrderId_Released_AndRepliedWithStockReturned()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var reservationId = Guid.NewGuid();
        host.InventoryApi.Respond = (request, _, _) => Task.FromResult(request.Method == HttpMethod.Get
            ? Reservation(command.OrderId, reservationId, ReservationOutcome.Reserved)
            : Reservation(command.OrderId, reservationId, ReservationOutcome.Released));

        await host.DeliverAsync(command);

        Assert.Collection(
            host.InventoryApi.Requests,
            lookup =>
            {
                Assert.Equal(HttpMethod.Get, lookup.Method);
                Assert.Equal("/v1/reservations", lookup.Path);
                Assert.Equal(WorkerTestSettings.ApiKey, lookup.ApiKey);
            },
            release =>
            {
                Assert.Equal(HttpMethod.Post, release.Method);
                Assert.Equal($"/v1/reservations/{reservationId}/release", release.Path);
                Assert.Equal(WorkerTestSettings.ApiKey, release.ApiKey);
            });

        var reply = Assert.Single(host.Harness.Sent.Select<InventoryReleased>().ToList());
        Assert.Equal("/fulfillment-replies", reply.Context.DestinationAddress!.AbsolutePath);
        Assert.Equal(command.OrderId, reply.Context.CorrelationId);
        Assert.Equal(new InventoryReleased(command.OrderId, command.CommandId, reservationId, StockReturned: true), reply.Context.Message);
    }

    [Fact]
    public async Task OrderWithoutAReservation_IsASuccessfulNoOp_AndNeverPostsAReservation()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

        await host.DeliverAsync(command);

        var lookup = Assert.Single(host.InventoryApi.Requests);
        Assert.Equal(HttpMethod.Get, lookup.Method);
        var reply = Assert.Single(host.Harness.Sent.Select<InventoryReleased>().ToList());
        Assert.Equal(new InventoryReleased(command.OrderId, command.CommandId, null, StockReturned: false), reply.Context.Message);
        Assert.Empty(DeadLettered(host));
    }

    [Theory]
    [InlineData(ReservationOutcome.Released, true)]
    [InlineData(ReservationOutcome.InsufficientStock, false)]
    public async Task ReservationThatHoldsNothing_IsNotReleasedAgain(ReservationOutcome outcome, bool stockReturned)
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var reservationId = Guid.NewGuid();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(Reservation(command.OrderId, reservationId, outcome));

        await host.DeliverAsync(command);

        Assert.Single(host.InventoryApi.Requests);
        var reply = Assert.Single(host.Harness.Sent.Select<InventoryReleased>().ToList());
        Assert.Equal(new InventoryReleased(command.OrderId, command.CommandId, reservationId, stockReturned), reply.Context.Message);
    }

    [Fact]
    public async Task PersistentInventoryApiFailure_IsDeadLetteredOnce_WithoutAReply()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        await host.DeliverAsync(command);

        var alert = Assert.Single(DeadLettered(host));
        Assert.Contains(command.OrderId.ToString(), alert.Message);
        Assert.Empty(host.Harness.Sent.Select<IFulfillmentReply>().ToList());
    }

    [Fact]
    public async Task LogScopeCarriesTheOrderId()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

        await host.DeliverAsync(command);

        var consumerLines = host.Logs.Entries.Where(e => e.Category == typeof(ReleaseInventoryConsumer).FullName).ToList();
        Assert.NotEmpty(consumerLines);
        Assert.All(consumerLines, e => Assert.Equal(command.OrderId, e.ScopeValue("OrderId")));
    }

    private static ReleaseInventory NewCommand()
    {
        var orderId = Guid.NewGuid();
        return new ReleaseInventory(CommandIds.For<ReleaseInventory>(orderId), orderId);
    }

    private static HttpResponseMessage Reservation(Guid orderId, Guid reservationId, ReservationOutcome outcome) =>
        StubApiHandler.Json(HttpStatusCode.OK, new ReservationResult(reservationId, orderId, outcome, outcome.ToString(), []));

    private static List<LogEntry> DeadLettered(WorkerTestHost host) =>
        host.Logs.Entries.Where(e => e.EventId == BuildingBlocks.Messaging.Workers.MessagingLogEvents.MessageDeadLettered).ToList();
}
