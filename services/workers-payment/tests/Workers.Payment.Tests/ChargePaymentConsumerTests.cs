using System.Diagnostics;
using System.Net;
using System.Text.Json;
using BuildingBlocks.Messaging.Workers;
using FakePaymentGateway.Contracts;
using Integration.EventBus.Commands;
using Integration.EventBus.Events;
using Integration.EventBus.Replies;
using MassTransit;
using MeshLoom.Testing.Workers;
using Microsoft.Extensions.DependencyInjection;
using Polly.Timeout;
using Workers.Payment.Clients;
using Workers.Payment.Consumers;

namespace Workers.Payment.Tests;

/// <summary>
/// ChargePaymentConsumer through its real middleware and HttpClient pipelines (see
/// <see cref="WorkerTestHost"/>). No containers: FakePaymentGateway's idempotency has its own
/// tests. These pin down the worker's side of the contract since Milestone 4: what it calls, the
/// reply it sends to the saga (and that it sends nothing else), what it logs, and how it behaves
/// when a call fails.
/// </summary>
public class ChargePaymentConsumerTests
{
    private const string FullToken = WorkerTestHost.PaymentMethodToken;

    [Fact]
    public async Task Approved_ChargesWithOrderIdAsIdempotencyKey_AndRepliesPaymentCharged_AndNothingElse()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var chargeId = Guid.NewGuid();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Charge(command, ChargeStatus.Approved, chargeId: chargeId));

        await host.DeliverAsync(command);

        var charge = Assert.Single(host.PaymentGateway.Requests);
        Assert.Equal(HttpMethod.Post, charge.Method);
        Assert.Equal("/v1/charges", charge.Path);
        Assert.Equal(WorkerTestSettings.ApiKey, charge.ApiKey);
        Assert.Equal(command.OrderId.ToString(), charge.IdempotencyKey);
        using (var body = JsonDocument.Parse(charge.Body))
        {
            Assert.Equal(command.OrderId, body.RootElement.GetProperty("orderId").GetGuid());
            Assert.Equal(command.Amount, body.RootElement.GetProperty("amount").GetDecimal());
            Assert.Equal(FullToken, body.RootElement.GetProperty("cardToken").GetString());
        }

        var reply = Assert.Single(host.Harness.Sent.Select<PaymentCharged>().ToList());
        Assert.Equal("/fulfillment-replies", reply.Context.DestinationAddress!.AbsolutePath);
        Assert.Equal(command.OrderId, reply.Context.CorrelationId);
        Assert.Equal(new PaymentCharged(command.OrderId, command.CommandId, chargeId), reply.Context.Message);

        // A task executor since Milestone 4: no ArrangeShipment, no other message (besides the
        // test's own ChargePayment, which the harness records too).
        Assert.Empty(host.Harness.Sent.Select<ArrangeShipment>().ToList());
        Assert.Single(host.Harness.Sent.Select<object>(m => m.MessageType != typeof(ChargePayment)).ToList());
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task Declined_RepliesPaymentDeclinedWithTheReason_AsABusinessOutcome_NotAFault()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Charge(command, ChargeStatus.Declined, "Amount exceeds the gateway's limit."));

        await host.DeliverAsync(command);

        var reply = Assert.Single(host.Harness.Sent.Select<PaymentDeclined>().ToList());
        Assert.Equal(new PaymentDeclined(command.OrderId, command.CommandId, "Amount exceeds the gateway's limit."), reply.Context.Message);
        Assert.Single(host.PaymentGateway.Requests);
        Assert.Empty(Faults(host));
        Assert.Empty(DeadLettered(host));
    }

    [Theory]
    [InlineData(ChargeStatus.Voided)]
    [InlineData(ChargeStatus.Refunded)]
    public async Task CompensatedOrder_IsADeclineReply_AlreadyCompensated(ChargeStatus status)
    {
        // A stale ChargePayment reaching an order the saga already compensated: the gateway answers
        // with the refund's Voided tombstone (or the refunded charge) instead of charging (Milestone 4b).
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Charge(command, status));

        await host.DeliverAsync(command);

        var reply = Assert.Single(host.Harness.Sent.Select<PaymentDeclined>().ToList());
        Assert.Equal(FulfillmentReplies.AlreadyCompensated, reply.Context.Message.Reason);
        Assert.Empty(host.Harness.Sent.Select<PaymentCharged>().ToList());
        Assert.Empty(Faults(host));
    }

    [Fact]
    public async Task SameMessageDeliveredTwice_UsesSameIdempotencyKey_AndRepliesIdentically()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var chargeId = Guid.NewGuid();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Charge(command, ChargeStatus.Approved, chargeId: chargeId));

        await host.SendAsync(command);
        await host.SendAsync(command);
        await host.Harness.InactivityTask;

        // Both charges carry the same key, so the real gateway replays the first instead of
        // charging twice.
        Assert.Equal(2, host.PaymentGateway.Requests.Count);
        Assert.All(host.PaymentGateway.Requests, r => Assert.Equal(command.OrderId.ToString(), r.IdempotencyKey));

        // Two identical replies: the saga takes the first and ignores the other.
        var replies = host.Harness.Sent.Select<PaymentCharged>().Select(s => s.Context.Message).ToList();
        Assert.Equal(2, replies.Count);
        Assert.Single(replies.Distinct());
        Assert.Empty(Faults(host));
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task Gateway503TwiceThen200_IsAbsorbedByTheResiliencePipeline_WithTheSameIdempotencyKey()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.PaymentGateway.Respond = (_, call, _) => Task.FromResult(call <= 2
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Charge(command, ChargeStatus.Approved));

        await host.DeliverAsync(command);

        Assert.Equal(3, host.PaymentGateway.Requests.Count);
        Assert.All(host.PaymentGateway.Requests, r =>
        {
            Assert.Equal(WorkerTestSettings.ApiKey, r.ApiKey);
            Assert.Equal(command.OrderId.ToString(), r.IdempotencyKey);
        });
        Assert.Single(host.Harness.Sent.Select<PaymentCharged>().ToList());
        Assert.Empty(Faults(host));
    }

    [Fact]
    public async Task HangingGateway_EachAttemptTimesOutAtTheConfiguredAttemptTimeout()
    {
        await using var host = await WorkerTestHost.StartAsync();
        host.PaymentGateway.Respond = async (_, _, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new UnreachableException();
        };
        var client = host.Provider.GetRequiredService<PaymentGatewayClient>();

        var stopwatch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutRejectedException>(() =>
            client.ChargeAsync(new ChargeRequest(Guid.NewGuid(), 10m, FullToken), Guid.NewGuid().ToString(), CancellationToken.None));
        stopwatch.Stop();

        // 1 + MaxRetryAttempts attempts, each cut off at the 300 ms attempt timeout: about
        // 1.2 s in total. Without a timeout, this would hang forever.
        var attempts = 1 + WorkerTestSettings.HttpMaxRetryAttempts;
        Assert.Equal(attempts, host.PaymentGateway.Requests.Count);
        Assert.True(
            stopwatch.Elapsed < (WorkerTestSettings.AttemptTimeout * attempts) + TimeSpan.FromSeconds(2),
            $"Took {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task PersistentGateway503_IsDeadLetteredOnceAfterRetriesAndDelayedRedeliveries_WithoutAReply()
    {
        using var metrics = new MeshLoom.Testing.MetricCapture(BuildingBlocks.Observability.BusinessMetrics.MeterName);
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        await host.DeliverAsync(command);
        await host.Logs.WaitForDeadLetterAsync();

        var deliveries = 1 + WorkerTestSettings.DelayedRedeliveryIntervals.Length;
        var messageAttempts = 1 + WorkerConsumerPipeline.RetryLimit;
        Assert.Equal(deliveries * messageAttempts * (1 + WorkerTestSettings.HttpMaxRetryAttempts), host.PaymentGateway.Requests.Count);
        Assert.Empty(host.Harness.Sent.Select<IFulfillmentReply>().ToList());
        Assert.Empty(host.Harness.Published.Select<Fault<ChargePayment>>().ToList());

        // Exactly one alert, although payment-queue's endpoint hosts two consumers, each applying
        // the worker pipeline.
        var alert = Assert.Single(DeadLettered(host));
        Assert.Contains(command.OrderId.ToString(), alert.Message);
        Assert.Contains("payment-queue", alert.Message);
        Assert.Contains(nameof(HttpRequestException), alert.Message);
        Assert.Contains($"{WorkerTestSettings.DelayedRedeliveryIntervals.Length} delayed redeliveries", alert.Message);

        // Milestone 6: the messages.dead_lettered metric, recorded next to the alert, tagged with
        // the queue. (Other test classes may dead-letter on payment-queue at the same time, so
        // this checks presence, not a count; the single alert above is the "exactly once".)
        Assert.Contains(("messages.dead_lettered", 1.0, "queue=payment-queue"), metrics.Measurements);
    }

    [Fact]
    public async Task FailureThatClearsAfterTheFirstDelayedRedelivery_Succeeds_WithoutMessageDeadLettered()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var callsInFirstDelivery = (1 + WorkerConsumerPipeline.RetryLimit) * (1 + WorkerTestSettings.HttpMaxRetryAttempts);
        host.PaymentGateway.Respond = (_, call, _) => Task.FromResult(call <= callsInFirstDelivery
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Charge(command, ChargeStatus.Approved));

        await host.DeliverAsync(command);

        Assert.Equal(callsInFirstDelivery + 1, host.PaymentGateway.Requests.Count);
        Assert.Single(host.Harness.Sent.Select<PaymentCharged>().ToList());
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task NonTransient400_IsNotRetriedOrRedelivered_AndIsDeadLettered()
    {
        await using var host = await WorkerTestHost.StartAsync();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));

        await host.DeliverAsync(NewCommand());

        Assert.Single(host.PaymentGateway.Requests);
        Assert.Single(Faults(host));
        Assert.Contains(nameof(NonTransientDownstreamException), Assert.Single(DeadLettered(host)).Message);
    }

    [Fact]
    public async Task FaultAfterTheReply_InMemoryOutboxDiscardsIt()
    {
        var filter = new ThrowAfterConsumeFilter<ChargePaymentConsumer>();
        await using var host = await WorkerTestHost.StartAsync(consumer => consumer.UseFilter(filter));
        var command = NewCommand();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Charge(command, ChargeStatus.Approved));

        await host.DeliverAsync(command);
        await host.Logs.WaitForDeadLetterAsync();

        var attempts = (1 + WorkerTestSettings.DelayedRedeliveryIntervals.Length) * (1 + WorkerConsumerPipeline.RetryLimit);
        Assert.Equal(attempts, filter.ConsumerCompletions);
        Assert.Empty(host.Harness.Sent.Select<PaymentCharged>().ToList());
        Assert.Single(DeadLettered(host));
    }

    [Fact]
    public async Task LogScopeCarriesTheOrderId()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Charge(command, ChargeStatus.Approved));

        await host.DeliverAsync(command);

        var consumerLines = host.Logs.Entries.Where(e => e.Category == typeof(ChargePaymentConsumer).FullName).ToList();
        Assert.NotEmpty(consumerLines);
        Assert.All(consumerLines, e => Assert.Equal(command.OrderId, e.ScopeValue("OrderId")));
    }

    [Fact]
    public async Task TheFullPaymentTokenNeverAppearsInAnyLogOutput()
    {
        // Every path that logs: approval, decline, and a dead-lettered failure (whose exception
        // is logged too), with every category captured at Debug.
        await using var host = await WorkerTestHost.StartAsync();
        var approved = NewCommand();
        var declined = NewCommand();
        var failing = NewCommand();
        host.PaymentGateway.Respond = (request, _, _) =>
        {
            var orderId = JsonDocument.Parse(request.Body).RootElement.GetProperty("orderId").GetGuid();
            return Task.FromResult(
                orderId == approved.OrderId ? Charge(approved, ChargeStatus.Approved)
                : orderId == declined.OrderId ? Charge(declined, ChargeStatus.Declined, "Card declined by issuer.")
                : new HttpResponseMessage(HttpStatusCode.BadRequest));
        };

        foreach (var command in new[] { approved, declined, failing })
        {
            await host.SendAsync(command);
        }

        await host.Harness.InactivityTask;

        Assert.Single(DeadLettered(host));
        Assert.Contains(host.Logs.Entries, e => e.Message.Contains(PaymentMethodTokenMasking.Mask(FullToken)!));
        Assert.DoesNotContain(host.Logs.Entries, e => e.AllText.Contains(FullToken));
        Assert.DoesNotContain(host.Logs.Entries, e => e.AllText.Contains(FullToken[..^4]));
    }

    [Fact]
    public async Task TheTokenIsFetchedJustInTime_FromOrdersApi_BeforeCharging()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Charge(command, ChargeStatus.Approved));

        await host.DeliverAsync(command);

        var fetch = Assert.Single(host.OrdersApi.Requests);
        Assert.Equal(HttpMethod.Get, fetch.Method);
        Assert.Equal($"/v1/internal/orders/{command.OrderId}/payment-method", fetch.Path);
        Assert.Equal(WorkerTestSettings.ApiKey, fetch.ApiKey);
        using var body = JsonDocument.Parse(Assert.Single(host.PaymentGateway.Requests).Body);
        Assert.Equal(FullToken, body.RootElement.GetProperty("cardToken").GetString());
        Assert.Single(host.Harness.Sent.Select<PaymentCharged>().ToList());
    }

    [Fact]
    public async Task NoPaymentMethodOnFile_IsADeclineReply_NotARetryLoop_AndNothingIsCharged()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.OrdersApi.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

        await host.DeliverAsync(command);

        Assert.Single(host.OrdersApi.Requests);
        Assert.Empty(host.PaymentGateway.Requests);
        var reply = Assert.Single(host.Harness.Sent.Select<PaymentDeclined>().ToList());
        Assert.Equal(ChargePaymentConsumer.NoPaymentMethod, reply.Context.Message.Reason);
        Assert.Empty(Faults(host));
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task ACommandStillCarryingAToken_IsChargedWithIt_WithoutAFetch()
    {
        // Sent before Milestone 4b.
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand() with { PaymentMethodToken = "pm_legacy_mc_5555555555554444" };
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Charge(command, ChargeStatus.Approved));

        await host.DeliverAsync(command);

        Assert.Empty(host.OrdersApi.Requests);
        using var body = JsonDocument.Parse(Assert.Single(host.PaymentGateway.Requests).Body);
        Assert.Equal("pm_legacy_mc_5555555555554444", body.RootElement.GetProperty("cardToken").GetString());
    }

    [Fact]
    public void ChargePaymentToString_MasksTheToken()
    {
        var text = (NewCommand() with { PaymentMethodToken = FullToken }).ToString();

        Assert.DoesNotContain(FullToken, text);
        Assert.Contains(PaymentMethodTokenMasking.Mask(FullToken)!, text);
    }

    private static ChargePayment NewCommand()
    {
        // As the saga sends it since Milestone 4b: no token, so the worker fetches it just in time.
        var orderId = Guid.NewGuid();
        return new ChargePayment(
            CommandIds.For<ChargePayment>(orderId),
            orderId,
            59.97m,
            PaymentMethodToken: null,
            "Ada Lovelace",
            "1 Analytical Engine Way");
    }

    private static HttpResponseMessage Charge(ChargePayment command, ChargeStatus status, string? declineReason = null, Guid? chargeId = null) =>
        StubApiHandler.Json(HttpStatusCode.OK, new ChargeResult(
            chargeId ?? Guid.NewGuid(),
            command.OrderId,
            status,
            command.Amount,
            PaymentMethodTokenMasking.Mask(FullToken)!,
            declineReason));

    /// <summary>Deliveries whose consume ended in an exception. The harness records one entry per
    /// MessageId, so for a transient failure that went through delayed redelivery, assert on
    /// <see cref="DeadLettered"/> instead.</summary>
    private static List<MassTransit.Testing.IReceivedMessage<ChargePayment>> Faults(WorkerTestHost host) =>
        host.Harness.Consumed.Select<ChargePayment>(m => m.Exception is not null).ToList();

    private static List<LogEntry> DeadLettered(WorkerTestHost host) =>
        host.Logs.Entries.Where(e => e.EventId == MessagingLogEvents.MessageDeadLettered).ToList();
}
