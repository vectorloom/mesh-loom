using System.Net;
using FakeShippingCarrier.Contracts;
using Integration.EventBus.Commands;
using Integration.EventBus.Replies;
using MeshLoom.Testing.Workers;
using Shipping.Contracts;
using Workers.Shipping.Consumers;

namespace Workers.Shipping.Tests;

/// <summary>
/// CancelShipmentConsumer, the saga's shipping compensation (Milestone 4b): cancel by OrderId at
/// Shipping.Api, then at the carrier only if a real shipment existed.
/// </summary>
public class CancelShipmentConsumerTests
{
    [Fact]
    public async Task ExistingShipment_IsCancelledByOrder_AndAtTheCarrier()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var shipmentId = Guid.NewGuid();
        host.ShippingApi.Respond = (_, _, _) => Task.FromResult(Cancellation(command.OrderId, shipmentId, existed: true));
        host.Carrier.Respond = (_, _, _) => Task.FromResult(StubApiHandler.Json(
            HttpStatusCode.OK,
            new CarrierShipmentResult(Guid.NewGuid(), shipmentId, "FSC1", new DateOnly(2026, 10, 7), CarrierShipmentStatus.Cancelled)));

        await host.DeliverAsync(command);

        var cancel = Assert.Single(host.ShippingApi.Requests);
        Assert.Equal(HttpMethod.Post, cancel.Method);
        Assert.Equal($"/v1/shipments/by-order/{command.OrderId}/cancel", cancel.Path);
        Assert.Equal(WorkerTestSettings.ApiKey, cancel.ApiKey);
        var carrierCancel = Assert.Single(host.Carrier.Requests);
        Assert.Equal($"/v1/carrier/shipments/{shipmentId}/cancel", carrierCancel.Path);
        Assert.Equal(WorkerTestSettings.ApiKey, carrierCancel.ApiKey);

        var reply = Assert.Single(host.Harness.Sent.Select<ShipmentCancelled>().ToList());
        Assert.Equal("/fulfillment-replies", reply.Context.DestinationAddress!.AbsolutePath);
        Assert.Equal(new ShipmentCancelled(command.OrderId, command.CommandId, shipmentId, CarrierCancelled: true), reply.Context.Message);
    }

    [Fact]
    public async Task OrderWithoutAShipment_GetsATombstone_AndTheCarrierIsNotCalled()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.ShippingApi.Respond = (_, _, _) => Task.FromResult(Cancellation(command.OrderId, Guid.NewGuid(), existed: false));

        await host.DeliverAsync(command);

        Assert.Empty(host.Carrier.Requests);
        var reply = Assert.Single(host.Harness.Sent.Select<ShipmentCancelled>().ToList());
        Assert.Equal(new ShipmentCancelled(command.OrderId, command.CommandId, null, CarrierCancelled: false), reply.Context.Message);
    }

    [Fact]
    public async Task PersistentShippingApiFailure_IsDeadLetteredOnce_WithoutAReply()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.ShippingApi.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        await host.DeliverAsync(command);

        Assert.Single(host.Logs.Entries, e => e.EventId == BuildingBlocks.Messaging.Workers.MessagingLogEvents.MessageDeadLettered);
        Assert.Empty(host.Harness.Sent.Select<IFulfillmentReply>().ToList());
    }

    [Fact]
    public async Task LogScopeCarriesTheOrderId()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.ShippingApi.Respond = (_, _, _) => Task.FromResult(Cancellation(command.OrderId, Guid.NewGuid(), existed: false));

        await host.DeliverAsync(command);

        var lines = host.Logs.Entries.Where(e => e.Category == typeof(CancelShipmentConsumer).FullName).ToList();
        Assert.NotEmpty(lines);
        Assert.All(lines, e => Assert.Equal(command.OrderId, e.ScopeValue("OrderId")));
    }

    private static CancelShipment NewCommand()
    {
        var orderId = Guid.NewGuid();
        return new CancelShipment(CommandIds.For<CancelShipment>(orderId), orderId);
    }

    private static HttpResponseMessage Cancellation(Guid orderId, Guid shipmentId, bool existed) =>
        StubApiHandler.Json(HttpStatusCode.OK, new CancelShipmentResponse(
            new ShipmentResponse(shipmentId, orderId, existed ? "Ada" : string.Empty, existed ? "1 Way" : string.Empty, "Cancelled", DateTimeOffset.UtcNow),
            existed));
}
