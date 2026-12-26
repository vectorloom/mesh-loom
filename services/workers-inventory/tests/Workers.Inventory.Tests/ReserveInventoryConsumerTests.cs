using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Integration.EventBus.Commands;
using Integration.EventBus.Replies;
using Inventory.Contracts;
using MassTransit;
using MeshLoom.Testing.Workers;
using Microsoft.Extensions.DependencyInjection;
using Polly.Timeout;
using Workers.Inventory.Clients;
using Workers.Inventory.Consumers;

namespace Workers.Inventory.Tests;

/// <summary>
/// ReserveInventoryConsumer through its real middleware and HttpClient pipelines (see
/// <see cref="WorkerTestHost"/>). No containers: Inventory.Api's idempotency has real integration
/// tests; these pin down the worker's side of the contract since Milestone 4: what it calls, the
/// reply it sends the saga, and how it behaves when a call fails.
/// </summary>
public class ReserveInventoryConsumerTests
{
    private static readonly Guid ProductId = Guid.NewGuid();

    [Fact]
    public async Task Reserved_RepliesInventoryReserved_AndSendsNothingElse()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var reservationId = Guid.NewGuid();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(Reservation(command, ReservationOutcome.Reserved, reservationId: reservationId));

        await host.DeliverAsync(command);

        var reserve = Assert.Single(host.InventoryApi.Requests);
        Assert.Equal(HttpMethod.Post, reserve.Method);
        Assert.Equal("/v1/reservations", reserve.Path);
        Assert.Equal(WorkerTestSettings.ApiKey, reserve.ApiKey);
        using (var body = JsonDocument.Parse(reserve.Body))
        {
            Assert.Equal(command.OrderId, body.RootElement.GetProperty("orderId").GetGuid());
            var line = Assert.Single(body.RootElement.GetProperty("lines").EnumerateArray());
            Assert.Equal(ProductId, line.GetProperty("productId").GetGuid());
            Assert.Equal(3, line.GetProperty("quantity").GetInt32());
        }

        var reply = Assert.Single(host.Harness.Sent.Select<InventoryReserved>().ToList());
        Assert.Equal("/fulfillment-replies", reply.Context.DestinationAddress!.AbsolutePath);
        Assert.Equal(command.OrderId, reply.Context.CorrelationId);
        Assert.Equal(new InventoryReserved(command.OrderId, command.CommandId, reservationId), reply.Context.Message);

        // A task executor since Milestone 4: no ChargePayment, no other message (besides the
        // test's own ReserveInventory, which the harness records too).
        Assert.Empty(host.Harness.Sent.Select<ChargePayment>().ToList());
        Assert.Single(host.Harness.Sent.Select<object>(m => m.MessageType != typeof(ReserveInventory)).ToList());
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task InsufficientStock_RepliesInventoryReservationFailed_AsABusinessOutcome_NotAFault()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(
            Reservation(command, ReservationOutcome.InsufficientStock, HttpStatusCode.UnprocessableEntity));

        await host.DeliverAsync(command);

        var reply = Assert.Single(host.Harness.Sent.Select<InventoryReservationFailed>().ToList());
        Assert.Equal(new InventoryReservationFailed(command.OrderId, command.CommandId, "Insufficient stock for one or more lines."), reply.Context.Message);
        Assert.Single(host.InventoryApi.Requests);
        Assert.Empty(Faults(host));
        Assert.Empty(DeadLettered(host));
    }

    [Theory]
    [InlineData(ReservationOutcome.AlreadyCancelled)]
    [InlineData(ReservationOutcome.Released)]
    public async Task CompensatedOrder_IsAFailureReply_AlreadyCompensated(ReservationOutcome outcome)
    {
        // A stale reserve reaching an order the saga already compensated: Inventory.Api answers with
        // the tombstone (AlreadyCancelled) instead of reserving (Milestone 4b).
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(Reservation(command, outcome, HttpStatusCode.UnprocessableEntity));

        await host.DeliverAsync(command);

        var reply = Assert.Single(host.Harness.Sent.Select<InventoryReservationFailed>().ToList());
        Assert.Equal(FulfillmentReplies.AlreadyCompensated, reply.Context.Message.Reason);
        Assert.Empty(host.Harness.Sent.Select<InventoryReserved>().ToList());
        Assert.Empty(Faults(host));
    }

    [Fact]
    public async Task SameMessageDeliveredTwice_RepliesIdentically_AndNeitherDeliveryFaults()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var reservationId = Guid.NewGuid();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(Reservation(command, ReservationOutcome.Reserved, reservationId: reservationId));

        await host.SendAsync(command);
        await host.SendAsync(command);
        await host.Harness.InactivityTask;

        // Inventory.Api is idempotent by OrderId (its own tests prove the replay); both requests
        // carry the same OrderId, and both replies are the same, so the saga sees one answer.
        Assert.Equal(2, host.InventoryApi.Requests.Count);
        Assert.All(host.InventoryApi.Requests, r => Assert.Contains(command.OrderId.ToString(), r.Body));
        var replies = host.Harness.Sent.Select<InventoryReserved>().Select(s => s.Context.Message).ToList();
        Assert.Equal(2, replies.Count);
        Assert.Single(replies.Distinct());
        Assert.Empty(Faults(host));
    }

    [Fact]
    public async Task InventoryApi503TwiceThen200_IsAbsorbedByTheResiliencePipeline()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.InventoryApi.Respond = (_, call, _) => Task.FromResult(call <= 2
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Reservation(command, ReservationOutcome.Reserved));

        await host.DeliverAsync(command);

        Assert.Equal(3, host.InventoryApi.Requests.Count);
        Assert.All(host.InventoryApi.Requests, r => Assert.Equal(WorkerTestSettings.ApiKey, r.ApiKey));
        Assert.Single(host.Harness.Sent.Select<InventoryReserved>().ToList());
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

        var attempts = 1 + WorkerTestSettings.HttpMaxRetryAttempts;
        Assert.Equal(attempts, host.InventoryApi.Requests.Count);
        Assert.True(
            stopwatch.Elapsed < (WorkerTestSettings.AttemptTimeout * attempts) + TimeSpan.FromSeconds(2),
            $"Took {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task PersistentInventoryApi503_FaultsAfterRetriesAndDelayedRedeliveries_AndLogsMessageDeadLetteredOnce()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        await host.DeliverAsync(command);
        await host.Logs.WaitForDeadLetterAsync();

        var deliveries = 1 + WorkerTestSettings.DelayedRedeliveryIntervals.Length;
        var messageAttempts = 1 + BuildingBlocks.Messaging.Workers.WorkerConsumerPipeline.RetryLimit;
        Assert.Equal(deliveries * messageAttempts * (1 + WorkerTestSettings.HttpMaxRetryAttempts), host.InventoryApi.Requests.Count);
        Assert.Empty(host.Harness.Sent.Select<IFulfillmentReply>().ToList());

        // Exactly one alert, although inventory-queue's endpoint hosts two consumers.
        var alert = Assert.Single(DeadLettered(host));
        Assert.Contains(command.OrderId.ToString(), alert.Message);
        Assert.Contains("inventory-queue", alert.Message);
        Assert.Contains($"{WorkerTestSettings.DelayedRedeliveryIntervals.Length} delayed redeliveries", alert.Message);
    }

    [Fact]
    public async Task FailureThatClearsAfterTheFirstDelayedRedelivery_Succeeds_WithoutMessageDeadLettered()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var callsInFirstDelivery = (1 + BuildingBlocks.Messaging.Workers.WorkerConsumerPipeline.RetryLimit) * (1 + WorkerTestSettings.HttpMaxRetryAttempts);
        host.InventoryApi.Respond = (_, call, _) => Task.FromResult(call <= callsInFirstDelivery
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Reservation(command, ReservationOutcome.Reserved));

        await host.DeliverAsync(command);

        // One call past what a single delivery's in-process retries can make: the success came
        // from the redelivered copy.
        Assert.Equal(callsInFirstDelivery + 1, host.InventoryApi.Requests.Count);
        Assert.Single(host.Harness.Sent.Select<InventoryReserved>().ToList());
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task FailedMessage_PublishesNoFaultEvent()
    {
        // Regression guard: a Fault<T> publish needs a topic, and topic operations hang on the
        // Service Bus emulator, stalling the consume (docs/architecture.md 2a).
        await using var host = await WorkerTestHost.StartAsync();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));

        await host.DeliverAsync(NewCommand());

        Assert.Single(Faults(host));
        Assert.Empty(host.Harness.Published.Select<Fault<ReserveInventory>>().ToList());
    }

    [Fact]
    public async Task NonTransient400_IsNotRetried_AndIsDeadLettered()
    {
        await using var host = await WorkerTestHost.StartAsync();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));

        await host.DeliverAsync(NewCommand());

        Assert.Single(host.InventoryApi.Requests);
        Assert.Single(Faults(host));
        Assert.Contains(nameof(NonTransientDownstreamException), Assert.Single(DeadLettered(host)).Message);
    }

    [Fact]
    public async Task FaultAfterTheReply_InMemoryOutboxDiscardsIt()
    {
        // ThrowAfterConsumeFilter sits inside the outbox and fails every attempt only after the
        // consumer has completed, i.e. after the reply was sent. Without the outbox, each
        // attempt's reply would already be on fulfillment-replies.
        var filter = new ThrowAfterConsumeFilter<ReserveInventoryConsumer>();
        await using var host = await WorkerTestHost.StartAsync(consumer => consumer.UseFilter(filter));
        var command = NewCommand();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(Reservation(command, ReservationOutcome.Reserved));

        await host.DeliverAsync(command);
        await host.Logs.WaitForDeadLetterAsync();

        var attempts = (1 + WorkerTestSettings.DelayedRedeliveryIntervals.Length) * (1 + BuildingBlocks.Messaging.Workers.WorkerConsumerPipeline.RetryLimit);
        Assert.Equal(attempts, filter.ConsumerCompletions);
        Assert.Empty(host.Harness.Sent.Select<InventoryReserved>().ToList());
        Assert.Single(DeadLettered(host));
    }

    [Fact]
    public async Task LogScopeCarriesTheOrderId()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.InventoryApi.Respond = (_, _, _) => Task.FromResult(Reservation(command, ReservationOutcome.Reserved));

        await host.DeliverAsync(command);

        var consumerLines = host.Logs.Entries.Where(e => e.Category == typeof(ReserveInventoryConsumer).FullName).ToList();
        Assert.NotEmpty(consumerLines);
        Assert.All(consumerLines, e => Assert.Equal(command.OrderId, e.ScopeValue("OrderId")));
    }

    private static ReserveInventory NewCommand()
    {
        var orderId = Guid.NewGuid();
        return new ReserveInventory(CommandIds.For<ReserveInventory>(orderId), orderId, [new ReserveInventoryLine(ProductId, 3)]);
    }

    private static HttpResponseMessage Reservation(
        ReserveInventory command,
        ReservationOutcome outcome,
        HttpStatusCode status = HttpStatusCode.OK,
        Guid? reservationId = null) =>
        StubApiHandler.Json(status, new ReservationResult(
            reservationId ?? Guid.NewGuid(),
            command.OrderId,
            outcome,
            outcome switch
            {
                ReservationOutcome.Reserved => "Stock reserved.",
                ReservationOutcome.Released => "Reservation released.",
                ReservationOutcome.AlreadyCancelled => "The order was already compensated; nothing was reserved.",
                _ => "Insufficient stock for one or more lines.",
            },
            command.Lines.Select(l => new ReservationLineRequest(l.ProductId, l.Quantity)).ToList()));

    /// <summary>Deliveries whose consume ended in an exception. The harness records one entry per
    /// MessageId, so for a transient failure that went through delayed redelivery, assert on
    /// <see cref="DeadLettered"/> instead.</summary>
    private static List<MassTransit.Testing.IReceivedMessage<ReserveInventory>> Faults(WorkerTestHost host) =>
        host.Harness.Consumed.Select<ReserveInventory>(m => m.Exception is not null).ToList();

    private static List<LogEntry> DeadLettered(WorkerTestHost host) =>
        host.Logs.Entries.Where(e => e.EventId == BuildingBlocks.Messaging.Workers.MessagingLogEvents.MessageDeadLettered).ToList();
}
