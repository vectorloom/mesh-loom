using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Integration.EventBus.Commands;
using Integration.EventBus.Events;
using Inventory.Contracts;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Polly.Timeout;
using Workers.Inventory.Clients;
using Workers.Inventory.Consumers;

namespace Workers.Inventory.Tests;

/// <summary>
/// OrderPlacedConsumer through its real middleware and HttpClient pipelines (see
/// <see cref="WorkerTestHost"/>). No containers: Inventory.Api's idempotency and Orders.Api's
/// transition table already have real integration tests; these pin down the worker's side of
/// the contract -- what it calls, what it sends, and how it behaves when a call fails.
/// </summary>
public class OrderPlacedConsumerTests
{
    private static readonly Guid ProductId = Guid.NewGuid();

    [Fact]
    public async Task HappyPath_ReservesMarksInventoryReserved_AndSendsOneChargePayment()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var order = NewOrder();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(Reservation(order, ReservationOutcome.Reserved));

        await host.DeliverAsync(order);

        var reservation = Assert.Single(host.InventoryApi.Requests);
        Assert.Equal(HttpMethod.Post, reservation.Method);
        Assert.Equal("/v1/reservations", reservation.Path);
        Assert.Equal(WorkerTestHost.ApiKey, reservation.ApiKey);
        using (var body = JsonDocument.Parse(reservation.Body))
        {
            Assert.Equal(order.OrderId, body.RootElement.GetProperty("orderId").GetGuid());
            var line = Assert.Single(body.RootElement.GetProperty("lines").EnumerateArray());
            Assert.Equal(ProductId, line.GetProperty("productId").GetGuid());
            Assert.Equal(3, line.GetProperty("quantity").GetInt32());
        }

        var statusUpdate = Assert.Single(host.OrdersApi.Requests);
        Assert.Equal(HttpMethod.Put, statusUpdate.Method);
        Assert.Equal($"/v1/internal/orders/{order.OrderId}/status", statusUpdate.Path);
        Assert.Equal(WorkerTestHost.ApiKey, statusUpdate.ApiKey);
        Assert.Equal("InventoryReserved", StatusIn(statusUpdate));

        var sent = Assert.Single(SentChargePayments(host));
        Assert.Equal("/payment-queue", sent.Context.DestinationAddress!.AbsolutePath);
        Assert.Equal(order.OrderId, sent.Context.CorrelationId);
        var command = sent.Context.Message;
        Assert.Equal(order.OrderId, command.OrderId);
        Assert.Equal(59.97m, command.Amount);
        Assert.Equal(order.PaymentMethodToken, command.PaymentMethodToken);
        Assert.Equal(order.RecipientName, command.RecipientName);
        Assert.Equal(order.ShippingAddress, command.ShippingAddress);
        Assert.Equal(OrderPlacedConsumer.ChargePaymentCommandId(order.OrderId), command.CommandId);
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task InsufficientStock_MarksOrderFailedWithReservationMessage_AndSendsNothing()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var order = NewOrder();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(Reservation(order, ReservationOutcome.InsufficientStock, HttpStatusCode.UnprocessableEntity));

        await host.DeliverAsync(order);

        var statusUpdate = Assert.Single(host.OrdersApi.Requests);
        Assert.Equal("Failed", StatusIn(statusUpdate));
        Assert.Equal("Not enough stock for product.", ReasonIn(statusUpdate));
        Assert.Empty(SentChargePayments(host));
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task RequiresReview_MakesNoHttpCalls_AndSendsNothing()
    {
        await using var host = await WorkerTestHost.StartAsync();

        await host.DeliverAsync(NewOrder(requiresReview: true));

        Assert.Empty(host.InventoryApi.Requests);
        Assert.Empty(host.OrdersApi.Requests);
        Assert.Empty(SentChargePayments(host));
        Assert.Contains(host.Logs.Entries, e => e.EventId == WorkerLogEvents.OrderSkippedPendingReview);
    }

    [Fact]
    public async Task MissingPaymentOrShippingDetails_FailsOrderWithoutReserving()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var order = NewOrder() with { PaymentMethodToken = null };

        await host.DeliverAsync(order);

        Assert.Empty(host.InventoryApi.Requests);
        Assert.Equal("Failed", StatusIn(Assert.Single(host.OrdersApi.Requests)));
        Assert.Empty(SentChargePayments(host));
    }

    [Fact]
    public async Task StaleRedelivery_StatusUpdate422_IsAcknowledgedWithoutRetryOrChargePayment()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var order = NewOrder();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(Reservation(order, ReservationOutcome.Reserved));
        host.OrdersApi.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity));

        await host.DeliverAsync(order);

        Assert.Single(host.OrdersApi.Requests);
        Assert.Empty(SentChargePayments(host));
        Assert.Empty(Faults(host));
        Assert.Empty(DeadLettered(host));
        Assert.Contains(host.Logs.Entries, e => e.EventId == WorkerLogEvents.StepAlreadyDone);
    }

    [Fact]
    public async Task SameMessageDeliveredTwice_UsesSameIdempotencyKey_AndNeitherDeliveryFaults()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var order = NewOrder();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(Reservation(order, ReservationOutcome.Reserved));

        await host.Harness.Bus.Publish(order);
        await host.Harness.Bus.Publish(order);
        await host.Harness.InactivityTask;

        Assert.Equal(2, host.InventoryApi.Requests.Count);
        Assert.All(host.InventoryApi.Requests, r =>
        {
            using var body = JsonDocument.Parse(r.Body);
            Assert.Equal(order.OrderId, body.RootElement.GetProperty("orderId").GetGuid());
        });

        // One ChargePayment per delivery at most, and both copies carry the same CommandId so
        // the payment step can recognize the duplicate.
        var sent = SentChargePayments(host);
        Assert.Equal(2, sent.Count);
        Assert.Single(sent.Select(s => s.Context.Message.CommandId).Distinct());
        Assert.Empty(Faults(host));
    }

    [Fact]
    public async Task InventoryApi503TwiceThen200_IsAbsorbedByTheResiliencePipeline()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var order = NewOrder();
        host.InventoryApi.Respond = (_, call, _) => Task.FromResult(call <= 2
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Reservation(order, ReservationOutcome.Reserved));

        await host.DeliverAsync(order);

        Assert.Equal(3, host.InventoryApi.Requests.Count);
        Assert.All(host.InventoryApi.Requests, r => Assert.Equal(WorkerTestHost.ApiKey, r.ApiKey));
        Assert.Single(SentChargePayments(host));
        Assert.Empty(Faults(host));
    }

    [Fact]
    public async Task HangingInventoryApi_EachAttemptTimesOutAtTheConfiguredAttemptTimeout()
    {
        await using var host = await WorkerTestHost.StartAsync();
        host.InventoryApi.Respond = async (_, _, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new UnreachableException();
        };
        var client = host.Provider.GetRequiredService<InventoryApiClient>();

        var stopwatch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutRejectedException>(() =>
            client.ReserveAsync(new ReserveStockRequest(Guid.NewGuid(), [new ReservationLineRequest(ProductId, 1)]), CancellationToken.None));
        stopwatch.Stop();

        // 1 + MaxRetryAttempts attempts, each cut off at the 300 ms attempt timeout: about
        // 1.2 s in total. Without a timeout, this would hang forever.
        var attempts = 1 + WorkerTestHost.HttpMaxRetryAttempts;
        Assert.Equal(attempts, host.InventoryApi.Requests.Count);
        Assert.True(
            stopwatch.Elapsed < (WorkerTestHost.AttemptTimeout * attempts) + TimeSpan.FromSeconds(2),
            $"Took {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task PersistentInventoryApi503_FaultsAfterRetriesAndDelayedRedeliveries_AndLogsMessageDeadLetteredOnce()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var order = NewOrder();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        await host.DeliverAsync(order);

        // Every delivery (the original plus one per delayed redelivery) runs 1 + RetryLimit
        // message attempts, each running the HTTP pipeline's own 1 + MaxRetryAttempts tries.
        var deliveries = 1 + WorkerTestHost.DelayedRedeliveryIntervals.Length;
        var messageAttempts = 1 + OrderPlacedConsumerDefinition.RetryLimit;
        Assert.Equal(deliveries * messageAttempts * (1 + WorkerTestHost.HttpMaxRetryAttempts), host.InventoryApi.Requests.Count);
        Assert.Empty(host.OrdersApi.Requests);
        Assert.Empty(SentChargePayments(host));

        // Only the last delivery faults out to the dead-letter queue, and only it is alerted on.
        var alert = Assert.Single(DeadLettered(host));
        Assert.Contains(order.OrderId.ToString(), alert.Message);
        Assert.Contains("order-placed-trigger", alert.Message);
        Assert.Contains(nameof(HttpRequestException), alert.Message);
        Assert.Contains($"{WorkerTestHost.DelayedRedeliveryIntervals.Length} delayed redeliveries", alert.Message);
    }

    [Fact]
    public async Task FailureThatClearsAfterTheFirstDelayedRedelivery_Succeeds_WithoutMessageDeadLettered()
    {
        // A short outage: Inventory.Api answers 503 for the whole first delivery (every message
        // retry and every HTTP retry inside it), then recovers before the first redelivery.
        await using var host = await WorkerTestHost.StartAsync();
        var order = NewOrder();
        var callsInFirstDelivery = (1 + OrderPlacedConsumerDefinition.RetryLimit) * (1 + WorkerTestHost.HttpMaxRetryAttempts);
        host.InventoryApi.Respond = (_, call, _) => Task.FromResult(call <= callsInFirstDelivery
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Reservation(order, ReservationOutcome.Reserved));

        await host.DeliverAsync(order);

        // One call past what a single delivery's in-process retries can make: the success came
        // from the redelivered copy.
        Assert.Equal(callsInFirstDelivery + 1, host.InventoryApi.Requests.Count);
        Assert.Equal("InventoryReserved", StatusIn(Assert.Single(host.OrdersApi.Requests)));
        Assert.Single(SentChargePayments(host));
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task FailedMessage_PublishesNoFaultEvent()
    {
        // Regression guard: a Fault<OrderPlaced> publish needs a topic, and topic operations
        // hang on the Service Bus emulator, stalling the consume (docs/architecture.md 2a).
        await using var host = await WorkerTestHost.StartAsync();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));

        await host.DeliverAsync(NewOrder());

        Assert.Single(Faults(host));
        Assert.Empty(host.Harness.Published.Select<Fault<OrderPlaced>>().ToList());
    }

    [Fact]
    public async Task NonTransient400_IsNotRetried_AndIsDeadLettered()
    {
        await using var host = await WorkerTestHost.StartAsync();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));

        await host.DeliverAsync(NewOrder());

        Assert.Single(host.InventoryApi.Requests);
        Assert.Single(Faults(host));
        Assert.Contains(nameof(NonTransientDownstreamException), Assert.Single(DeadLettered(host)).Message);
    }

    [Fact]
    public async Task StatusUpdateFailsAfterReservation_ConsumerFaultsBeforeEverSendingChargePayment()
    {
        // The consumer throws before it reaches the send, so this would pass with or without
        // the in-memory outbox. See FaultAfterTheSend_InMemoryOutboxDiscardsChargePayment for the
        // test that actually exercises it.
        await using var host = await WorkerTestHost.StartAsync();
        var order = NewOrder();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(Reservation(order, ReservationOutcome.Reserved));
        host.OrdersApi.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

        await host.DeliverAsync(order);

        Assert.NotEmpty(host.OrdersApi.Requests);
        Assert.Empty(SentChargePayments(host));
        Assert.Single(DeadLettered(host));
    }

    [Fact]
    public async Task FaultAfterTheSend_InMemoryOutboxDiscardsChargePayment()
    {
        // ThrowAfterConsumeFilter sits inside the outbox and fails every attempt only after
        // the consumer has completed, i.e. after context.Send(ChargePayment) has run. Without the
        // outbox, each attempt's ChargePayment would already be on payment-queue.
        var filter = new ThrowAfterConsumeFilter<OrderPlacedConsumer>();
        await using var host = await WorkerTestHost.StartAsync(consumer => consumer.UseFilter(filter));
        var order = NewOrder();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(Reservation(order, ReservationOutcome.Reserved));

        await host.DeliverAsync(order);

        // The consumer really did run to completion, send included, on every attempt...
        var attempts = (1 + WorkerTestHost.DelayedRedeliveryIntervals.Length) * (1 + OrderPlacedConsumerDefinition.RetryLimit);
        Assert.Equal(attempts, filter.ConsumerCompletions);
        Assert.Equal(attempts, host.OrdersApi.Requests.Count);
        Assert.Equal(
            attempts,
            host.Logs.Entries.Count(e => e.Message.StartsWith($"Reserved stock for order {order.OrderId}", StringComparison.Ordinal)));

        // ...and still not one ChargePayment left.
        Assert.Empty(SentChargePayments(host));
        Assert.Single(DeadLettered(host));
    }

    private static OrderPlaced NewOrder(bool requiresReview = false) => new(
        Guid.NewGuid(),
        DateTimeOffset.UtcNow,
        Guid.NewGuid(),
        "customer-1",
        59.97m,
        [new OrderPlacedLineItem(ProductId, 3, 19.99m)],
        "pm_test_visa_4242",
        "Ada Lovelace",
        "1 Analytical Engine Way",
        requiresReview);

    private static HttpResponseMessage Reservation(OrderPlaced order, ReservationOutcome outcome, HttpStatusCode status = HttpStatusCode.OK) =>
        StubApiHandler.Json(status, new ReservationResult(
            Guid.NewGuid(),
            order.OrderId,
            outcome,
            outcome == ReservationOutcome.Reserved ? "Reserved." : "Not enough stock for product.",
            order.Items.Select(i => new ReservationLineRequest(i.ProductId, i.Quantity)).ToList()));

    private static string? StatusIn(RecordedRequest request) =>
        JsonDocument.Parse(request.Body).RootElement.GetProperty("status").GetString();

    private static string? ReasonIn(RecordedRequest request) =>
        JsonDocument.Parse(request.Body).RootElement.GetProperty("reason").GetString();

    private static List<MassTransit.Testing.ISentMessage<ChargePayment>> SentChargePayments(WorkerTestHost host) =>
        host.Harness.Sent.Select<ChargePayment>().ToList();

    /// <summary>Deliveries whose consume ended in an exception (after retries). Faults are not
    /// published as Fault&lt;T&gt; events on this endpoint -- see NoFaultEventIsPublished. The
    /// harness records one entry per MessageId, so for a transient failure that went through
    /// delayed redelivery, assert on <see cref="DeadLettered"/> instead.</summary>
    private static List<MassTransit.Testing.IReceivedMessage<OrderPlaced>> Faults(WorkerTestHost host) =>
        host.Harness.Consumed.Select<OrderPlaced>(m => m.Exception is not null).ToList();

    private static List<LogEntry> DeadLettered(WorkerTestHost host) =>
        host.Logs.Entries.Where(e => e.EventId == WorkerLogEvents.MessageDeadLettered).ToList();
}
