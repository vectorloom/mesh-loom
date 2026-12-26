using System.Diagnostics;
using System.Net;
using System.Text.Json;
using BuildingBlocks.Messaging.Workers;
using FakeShippingCarrier.Contracts;
using Integration.EventBus.Commands;
using Integration.EventBus.Replies;
using MassTransit;
using MeshLoom.Testing.Workers;
using Microsoft.Extensions.DependencyInjection;
using Polly.Timeout;
using Shipping.Contracts;
using Workers.Shipping.Clients;
using Workers.Shipping.Consumers;

namespace Workers.Shipping.Tests;

/// <summary>
/// ArrangeShipmentConsumer through its real middleware and HttpClient pipelines (see
/// <see cref="WorkerTestHost"/>). No containers: Shipping.Api's idempotency and carrier-details
/// endpoint and FakeShippingCarrier's idempotency have their own tests. These pin down the
/// worker's side of the contract since Milestone 4: what it calls, with which keys, in which
/// order, the reply it sends the saga, and how it behaves when a call fails.
/// </summary>
public class ArrangeShipmentConsumerTests
{
    private static readonly DateOnly Eta = new(2026, 10, 5);

    [Fact]
    public async Task HappyPath_CreatesShipment_BooksCarrierKeyedByShipmentId_RecordsTracking_AndRepliesShipmentArranged()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var shipmentId = Guid.NewGuid();
        RespondWithShipment(host, command, shipmentId);
        host.Carrier.Respond = (_, _, _) => Task.FromResult(Booking(shipmentId, "FSC100000000001"));

        await host.DeliverAsync(command);

        var create = Assert.Single(host.ShippingApi.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal("/v1/shipments", create.Path);
        Assert.Equal(WorkerTestSettings.ApiKey, create.ApiKey);
        using (var body = JsonDocument.Parse(create.Body))
        {
            Assert.Equal(command.OrderId, body.RootElement.GetProperty("orderId").GetGuid());
            Assert.Equal(command.RecipientName, body.RootElement.GetProperty("recipientName").GetString());
            Assert.Equal(command.ShippingAddress, body.RootElement.GetProperty("address").GetString());
        }

        var booking = Assert.Single(host.Carrier.Requests);
        Assert.Equal("/v1/carrier/shipments", booking.Path);
        Assert.Equal(WorkerTestSettings.ApiKey, booking.ApiKey);
        Assert.Equal(shipmentId.ToString(), booking.IdempotencyKey);
        Assert.NotEqual(command.OrderId.ToString(), booking.IdempotencyKey);
        using (var body = JsonDocument.Parse(booking.Body))
        {
            Assert.Equal(shipmentId, body.RootElement.GetProperty("shipmentId").GetGuid());
            Assert.Equal(command.RecipientName, body.RootElement.GetProperty("recipientName").GetString());
            Assert.Equal(command.ShippingAddress, body.RootElement.GetProperty("address").GetString());
        }

        var record = Assert.Single(host.ShippingApi.Requests, r => r.Method == HttpMethod.Put);
        Assert.Equal($"/v1/shipments/{shipmentId}/carrier-details", record.Path);
        Assert.Equal(WorkerTestSettings.ApiKey, record.ApiKey);
        using (var body = JsonDocument.Parse(record.Body))
        {
            Assert.Equal("FSC100000000001", body.RootElement.GetProperty("trackingNumber").GetString());
            Assert.Equal("2026-10-05", body.RootElement.GetProperty("estimatedDeliveryDate").GetString());
        }

        var reply = Assert.Single(host.Harness.Sent.Select<ShipmentArranged>().ToList());
        Assert.Equal("/fulfillment-replies", reply.Context.DestinationAddress!.AbsolutePath);
        Assert.Equal(command.OrderId, reply.Context.CorrelationId);
        Assert.Equal(new ShipmentArranged(command.OrderId, command.CommandId, shipmentId, "FSC100000000001", Eta), reply.Context.Message);

        // No status update (the saga owns the order's status since Milestone 4) and no other
        // message besides the test's own ArrangeShipment.
        Assert.Single(host.Harness.Sent.Select<object>(m => m.MessageType != typeof(ArrangeShipment)).ToList());
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task CarrierRejection_RepliesShipmentFailed_AsABusinessOutcome_NotAFault()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var shipmentId = Guid.NewGuid();
        RespondWithShipment(host, command, shipmentId);
        host.Carrier.Respond = (_, _, _) => Task.FromResult(StubApiHandler.Json(
            HttpStatusCode.UnprocessableEntity,
            new { title = "Shipment rejected by the carrier.", detail = "The carrier cannot deliver to this address.", status = 422 }));

        await host.DeliverAsync(command);

        var reply = Assert.Single(host.Harness.Sent.Select<ShipmentFailed>().ToList());
        Assert.Equal(new ShipmentFailed(command.OrderId, command.CommandId, "The carrier cannot deliver to this address."), reply.Context.Message);
        Assert.Single(host.Carrier.Requests); // not retried
        Assert.DoesNotContain(host.ShippingApi.Requests, r => r.Method == HttpMethod.Put);
        Assert.Empty(host.Harness.Sent.Select<ShipmentArranged>().ToList());
        Assert.Empty(Faults(host));
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task CancelledShipment_IsAFailureReply_AlreadyCompensated_WithoutBookingTheCarrier()
    {
        // A stale ArrangeShipment for an order the saga already compensated: Shipping.Api returns
        // the cancellation tombstone instead of creating a shipment (Milestone 4b).
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        RespondWithShipment(host, command, Guid.NewGuid(), status: "Cancelled");

        await host.DeliverAsync(command);

        Assert.Empty(host.Carrier.Requests);
        var reply = Assert.Single(host.Harness.Sent.Select<ShipmentFailed>().ToList());
        Assert.Equal(FulfillmentReplies.AlreadyCompensated, reply.Context.Message.Reason);
        Assert.Empty(Faults(host));
    }

    [Fact]
    public async Task BookingCancelledAtTheCarrier_IsAFailureReply_AndNothingIsRecorded()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var shipmentId = Guid.NewGuid();
        RespondWithShipment(host, command, shipmentId);
        host.Carrier.Respond = (_, _, _) => Task.FromResult(StubApiHandler.Json(
            HttpStatusCode.OK,
            new CarrierShipmentResult(Guid.NewGuid(), shipmentId, string.Empty, default, CarrierShipmentStatus.Cancelled)));

        await host.DeliverAsync(command);

        Assert.DoesNotContain(host.ShippingApi.Requests, r => r.Method == HttpMethod.Put);
        var reply = Assert.Single(host.Harness.Sent.Select<ShipmentFailed>().ToList());
        Assert.Equal(FulfillmentReplies.AlreadyCompensated, reply.Context.Message.Reason);
        Assert.Empty(host.Harness.Sent.Select<ShipmentArranged>().ToList());
    }

    [Fact]
    public async Task SameMessageDeliveredTwice_ReusesTheCarrierShipment_ViaTheShipmentIdIdempotencyKey()
    {
        // Shipping.Api is idempotent by OrderId, so both deliveries get the same ShipmentId back,
        // and the carrier sees the same Idempotency-Key twice: the real carrier replays its first
        // booking (same tracking number) instead of booking a second one.
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var shipmentId = Guid.NewGuid();
        RespondWithShipment(host, command, shipmentId);
        host.Carrier.Respond = (_, _, _) => Task.FromResult(Booking(shipmentId, "FSC100000000002"));

        await host.SendAsync(command);
        await host.SendAsync(command);
        await host.Harness.InactivityTask;

        Assert.Equal(2, host.Carrier.Requests.Count);
        Assert.All(host.Carrier.Requests, r => Assert.Equal(shipmentId.ToString(), r.IdempotencyKey));
        var replies = host.Harness.Sent.Select<ShipmentArranged>().Select(m => m.Context.Message).ToList();
        Assert.Equal(2, replies.Count);
        Assert.Single(replies.Distinct());
        Assert.Empty(Faults(host));
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task RedeliveryAfterTrackingWasRecorded_DoesNotBookTheCarrierAgain()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var shipmentId = Guid.NewGuid();
        RespondWithShipment(host, command, shipmentId, trackingNumber: "FSC100000000003");

        await host.DeliverAsync(command);

        Assert.Empty(host.Carrier.Requests);
        Assert.DoesNotContain(host.ShippingApi.Requests, r => r.Method == HttpMethod.Put);
        var reply = Assert.Single(host.Harness.Sent.Select<ShipmentArranged>().ToList());
        Assert.Equal("FSC100000000003", reply.Context.Message.TrackingNumber);
    }

    [Fact]
    public async Task Carrier503TwiceThen200_IsAbsorbedByTheResiliencePipeline_WithTheSameIdempotencyKey()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var shipmentId = Guid.NewGuid();
        RespondWithShipment(host, command, shipmentId);
        host.Carrier.Respond = (_, call, _) => Task.FromResult(call <= 2
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Booking(shipmentId, "FSC100000000005"));

        await host.DeliverAsync(command);

        Assert.Equal(3, host.Carrier.Requests.Count);
        Assert.All(host.Carrier.Requests, r =>
        {
            Assert.Equal(WorkerTestSettings.ApiKey, r.ApiKey);
            Assert.Equal(shipmentId.ToString(), r.IdempotencyKey);
        });
        Assert.Single(host.Harness.Sent.Select<ShipmentArranged>().ToList());
        Assert.Empty(Faults(host));
    }

    [Fact]
    public async Task HangingCarrier_EachAttemptTimesOutAtTheConfiguredAttemptTimeout()
    {
        await using var host = await WorkerTestHost.StartAsync();
        host.Carrier.Respond = async (_, _, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new UnreachableException();
        };
        var client = host.Provider.GetRequiredService<ShippingCarrierClient>();

        var stopwatch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutRejectedException>(() =>
            client.CreateShipmentAsync(new CreateCarrierShipmentRequest(Guid.NewGuid(), "Ada", "1 Way"), Guid.NewGuid().ToString(), CancellationToken.None));
        stopwatch.Stop();

        var attempts = 1 + WorkerTestSettings.HttpMaxRetryAttempts;
        Assert.Equal(attempts, host.Carrier.Requests.Count);
        Assert.True(
            stopwatch.Elapsed < (WorkerTestSettings.AttemptTimeout * attempts) + TimeSpan.FromSeconds(2),
            $"Took {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task PersistentShippingApi503_IsDeadLetteredOnceAfterRetriesAndDelayedRedeliveries()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.ShippingApi.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        await host.DeliverAsync(command);
        await host.Logs.WaitForDeadLetterAsync();

        var deliveries = 1 + WorkerTestSettings.DelayedRedeliveryIntervals.Length;
        var messageAttempts = 1 + WorkerConsumerPipeline.RetryLimit;
        Assert.Equal(deliveries * messageAttempts * (1 + WorkerTestSettings.HttpMaxRetryAttempts), host.ShippingApi.Requests.Count);
        Assert.Empty(host.Carrier.Requests);
        Assert.Empty(host.Harness.Sent.Select<IFulfillmentReply>().ToList());
        Assert.Empty(host.Harness.Published.Select<Fault<ArrangeShipment>>().ToList());

        var alert = Assert.Single(DeadLettered(host));
        Assert.Contains(command.OrderId.ToString(), alert.Message);
        Assert.Contains("shipping-queue", alert.Message);
        Assert.Contains(nameof(HttpRequestException), alert.Message);
        Assert.Contains($"{WorkerTestSettings.DelayedRedeliveryIntervals.Length} delayed redeliveries", alert.Message);
    }

    [Fact]
    public async Task FailureThatClearsAfterTheFirstDelayedRedelivery_Succeeds_WithoutMessageDeadLettered()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var shipmentId = Guid.NewGuid();
        RespondWithShipment(host, command, shipmentId);
        var callsInFirstDelivery = (1 + WorkerConsumerPipeline.RetryLimit) * (1 + WorkerTestSettings.HttpMaxRetryAttempts);
        host.Carrier.Respond = (_, call, _) => Task.FromResult(call <= callsInFirstDelivery
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Booking(shipmentId, "FSC100000000006"));

        await host.DeliverAsync(command);

        Assert.Equal(callsInFirstDelivery + 1, host.Carrier.Requests.Count);
        Assert.All(host.Carrier.Requests, r => Assert.Equal(shipmentId.ToString(), r.IdempotencyKey));
        Assert.Single(host.Harness.Sent.Select<ShipmentArranged>().ToList());
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task NonTransient404FromCarrierDetails_IsNotRetriedOrRedelivered_AndIsDeadLettered()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var shipmentId = Guid.NewGuid();
        RespondWithShipment(host, command, shipmentId, carrierDetailsStatus: HttpStatusCode.NotFound);
        host.Carrier.Respond = (_, _, _) => Task.FromResult(Booking(shipmentId, "FSC100000000007"));

        await host.DeliverAsync(command);

        Assert.Single(host.Carrier.Requests);
        Assert.Single(host.ShippingApi.Requests, r => r.Method == HttpMethod.Put);
        Assert.Empty(host.Harness.Sent.Select<IFulfillmentReply>().ToList());
        Assert.Single(Faults(host));
        Assert.Contains(nameof(NonTransientDownstreamException), Assert.Single(DeadLettered(host)).Message);
    }

    [Fact]
    public async Task LogScopeCarriesTheOrderId()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var shipmentId = Guid.NewGuid();
        RespondWithShipment(host, command, shipmentId);
        host.Carrier.Respond = (_, _, _) => Task.FromResult(Booking(shipmentId, "FSC100000000008"));

        await host.DeliverAsync(command);

        var consumerLines = host.Logs.Entries.Where(e => e.Category == typeof(ArrangeShipmentConsumer).FullName).ToList();
        Assert.NotEmpty(consumerLines);
        Assert.All(consumerLines, e => Assert.Equal(command.OrderId, e.ScopeValue("OrderId")));
    }

    /// <summary>Milestone 6 part 5: the booking carries the OrderId as the shipper's reference
    /// (CreateCarrierShipmentRequest.OrderReference), so the carrier can log under it. The
    /// idempotency key stays the ShipmentId.</summary>
    [Fact]
    public async Task CarrierBooking_CarriesTheOrderIdAsOrderReference()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var shipmentId = Guid.NewGuid();
        RespondWithShipment(host, command, shipmentId);
        host.Carrier.Respond = (_, _, _) => Task.FromResult(Booking(shipmentId, "FSC100000000002"));

        await host.DeliverAsync(command);

        var booking = Assert.Single(host.Carrier.Requests);
        Assert.Equal(shipmentId.ToString(), booking.IdempotencyKey);
        using var body = JsonDocument.Parse(booking.Body);
        Assert.Equal(command.OrderId.ToString(), body.RootElement.GetProperty("orderReference").GetString());
    }

    private static ArrangeShipment NewCommand()
    {
        var orderId = Guid.NewGuid();
        return new ArrangeShipment(CommandIds.For<ArrangeShipment>(orderId), orderId, "Ada Lovelace", "1 Analytical Engine Way");
    }

    /// <summary>Shipping.Api stub: POST /v1/shipments returns the shipment (idempotent by
    /// OrderId, so always the same Id), PUT .../carrier-details answers
    /// <paramref name="carrierDetailsStatus"/>.</summary>
    private static void RespondWithShipment(
        WorkerTestHost host,
        ArrangeShipment command,
        Guid shipmentId,
        string? trackingNumber = null,
        HttpStatusCode carrierDetailsStatus = HttpStatusCode.OK,
        string status = "Created")
    {
        var shipment = new ShipmentResponse(
            shipmentId,
            command.OrderId,
            command.RecipientName,
            command.ShippingAddress,
            status,
            DateTimeOffset.UtcNow,
            trackingNumber,
            trackingNumber is null ? null : Eta);

        host.ShippingApi.Respond = (request, _, _) => Task.FromResult(request.Method == HttpMethod.Post
            ? StubApiHandler.Json(HttpStatusCode.OK, shipment)
            : new HttpResponseMessage(carrierDetailsStatus));
    }

    private static HttpResponseMessage Booking(Guid shipmentId, string trackingNumber) =>
        StubApiHandler.Json(HttpStatusCode.OK, new CarrierShipmentResult(Guid.NewGuid(), shipmentId, trackingNumber, Eta));

    /// <summary>Deliveries whose consume ended in an exception. The harness records one entry per
    /// MessageId, so for a transient failure that went through delayed redelivery, assert on
    /// <see cref="DeadLettered"/> instead.</summary>
    private static List<MassTransit.Testing.IReceivedMessage<ArrangeShipment>> Faults(WorkerTestHost host) =>
        host.Harness.Consumed.Select<ArrangeShipment>(m => m.Exception is not null).ToList();

    private static List<LogEntry> DeadLettered(WorkerTestHost host) =>
        host.Logs.Entries.Where(e => e.EventId == MessagingLogEvents.MessageDeadLettered).ToList();
}
