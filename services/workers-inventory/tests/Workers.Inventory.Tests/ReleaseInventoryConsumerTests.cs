using System.Net;
using Integration.EventBus.Commands;
using Integration.EventBus.Replies;
using Inventory.Contracts;
using MeshLoom.Testing.Workers;
using Workers.Inventory.Consumers;

namespace Workers.Inventory.Tests;

/// <summary>
/// ReleaseInventoryConsumer, the saga's inventory compensation: one call keyed by OrderId
/// (POST /v1/reservations/by-order/{orderId}/release, Milestone 4b), never a re-POSTed
/// reservation, and a successful reply whether stock came back or a tombstone was recorded.
/// </summary>
public class ReleaseInventoryConsumerTests
{
    [Fact]
    public async Task HeldReservation_IsReleasedByOrder_AndRepliedWithStockReturned()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var reservationId = Guid.NewGuid();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(Reservation(command.OrderId, reservationId, ReservationOutcome.Released));

        await host.DeliverAsync(command);

        var release = Assert.Single(host.InventoryApi.Requests);
        Assert.Equal(HttpMethod.Post, release.Method);
        Assert.Equal($"/v1/reservations/by-order/{command.OrderId}/release", release.Path);
        Assert.Equal(WorkerTestSettings.ApiKey, release.ApiKey);

        var reply = Assert.Single(host.Harness.Sent.Select<InventoryReleased>().ToList());
        Assert.Equal("/fulfillment-replies", reply.Context.DestinationAddress!.AbsolutePath);
        Assert.Equal(command.OrderId, reply.Context.CorrelationId);
        Assert.Equal(new InventoryReleased(command.OrderId, command.CommandId, reservationId, StockReturned: true), reply.Context.Message);
    }

    [Fact]
    public async Task OrderWithoutAReservation_GetsATombstone_AndASuccessfulReply()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(Reservation(command.OrderId, Guid.NewGuid(), ReservationOutcome.AlreadyCancelled));

        await host.DeliverAsync(command);

        Assert.Single(host.InventoryApi.Requests);
        Assert.DoesNotContain(host.InventoryApi.Requests, r => r.Path == "/v1/reservations");
        var reply = Assert.Single(host.Harness.Sent.Select<InventoryReleased>().ToList());
        Assert.Equal(new InventoryReleased(command.OrderId, command.CommandId, null, StockReturned: false), reply.Context.Message);
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task ReservationThatWasShortOfStock_IsANoOpReply()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var reservationId = Guid.NewGuid();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(Reservation(command.OrderId, reservationId, ReservationOutcome.InsufficientStock));

        await host.DeliverAsync(command);

        var reply = Assert.Single(host.Harness.Sent.Select<InventoryReleased>().ToList());
        Assert.Equal(new InventoryReleased(command.OrderId, command.CommandId, reservationId, StockReturned: false), reply.Context.Message);
    }

    [Fact]
    public async Task Conflict409_IsRetried_ThenSucceeds()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.InventoryApi.Respond = (_, call, _) => Task.FromResult(call == 1
            ? new HttpResponseMessage(HttpStatusCode.Conflict)
            : Reservation(command.OrderId, Guid.NewGuid(), ReservationOutcome.Released));

        await host.DeliverAsync(command);

        Assert.Equal(2, host.InventoryApi.Requests.Count);
        Assert.Single(host.Harness.Sent.Select<InventoryReleased>().ToList());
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
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(Reservation(command.OrderId, Guid.NewGuid(), ReservationOutcome.AlreadyCancelled));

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
