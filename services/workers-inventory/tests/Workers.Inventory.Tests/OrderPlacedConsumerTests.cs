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
    public async Task PersistentInventoryApi503_FaultsAfterMessageRetries_AndLogsMessageDeadLettered()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var order = NewOrder();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        await host.DeliverAsync(order);

        // Message retry: 1 + RetryLimit attempts, each running the HTTP pipeline's own
        // 1 + MaxRetryAttempts tries.
        var messageAttempts = 1 + OrderPlacedConsumerDefinition.RetryLimit;
        Assert.Equal(messageAttempts * (1 + WorkerTestHost.HttpMaxRetryAttempts), host.InventoryApi.Requests.Count);
        Assert.Empty(host.OrdersApi.Requests);
        Assert.Empty(SentChargePayments(host));
        Assert.Single(Faults(host));

        var alert = Assert.Single(DeadLettered(host));
        Assert.Contains(order.OrderId.ToString(), alert.Message);
        Assert.Contains("order-placed-trigger", alert.Message);
        Assert.Contains(nameof(HttpRequestException), alert.Message);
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
    public async Task StatusUpdateFailsAfterReservation_NoChargePaymentLeavesTheOutbox()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var order = NewOrder();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(Reservation(order, ReservationOutcome.Reserved));
        host.OrdersApi.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

        await host.DeliverAsync(order);

        Assert.NotEmpty(host.OrdersApi.Requests);
        Assert.Empty(SentChargePayments(host));
        Assert.Single(Faults(host));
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
    /// published as Fault&lt;T&gt; events on this endpoint -- see NoFaultEventIsPublished.</summary>
    private static List<MassTransit.Testing.IReceivedMessage<OrderPlaced>> Faults(WorkerTestHost host) =>
        host.Harness.Consumed.Select<OrderPlaced>(m => m.Exception is not null).ToList();

    private static List<LogEntry> DeadLettered(WorkerTestHost host) =>
        host.Logs.Entries.Where(e => e.EventId == WorkerLogEvents.MessageDeadLettered).ToList();
}
