using System.Diagnostics;
using System.Net;
using System.Text.Json;
using BuildingBlocks.Messaging.Workers;
using FakePaymentGateway.Contracts;
using Integration.EventBus.Commands;
using Integration.EventBus.Events;
using MassTransit;
using MeshLoom.Testing.Workers;
using Microsoft.Extensions.DependencyInjection;
using Polly.Timeout;
using Workers.Payment.Clients;
using Workers.Payment.Consumers;

namespace Workers.Payment.Tests;

/// <summary>
/// ChargePaymentConsumer through its real middleware and HttpClient pipelines (see
/// <see cref="WorkerTestHost"/>). No containers: FakePaymentGateway's idempotency and Orders.Api's
/// transition table have their own tests. These pin down the worker's side of the contract:
/// what it calls, what it sends, what it logs, and how it behaves when a call fails.
/// </summary>
public class ChargePaymentConsumerTests
{
    private const string FullToken = "pm_test_visa_4242424242424242";

    [Fact]
    public async Task Approved_ChargesWithOrderIdAsIdempotencyKey_MarksPaymentCharged_AndSendsOneArrangeShipment()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Charge(command, ChargeStatus.Approved));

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

        var statusUpdate = Assert.Single(host.OrdersApi.Requests);
        Assert.Equal(HttpMethod.Put, statusUpdate.Method);
        Assert.Equal($"/v1/internal/orders/{command.OrderId}/status", statusUpdate.Path);
        Assert.Equal(WorkerTestSettings.ApiKey, statusUpdate.ApiKey);
        Assert.Equal("PaymentCharged", StatusIn(statusUpdate));

        var sent = Assert.Single(SentArrangeShipments(host));
        Assert.Equal("/shipping-queue", sent.Context.DestinationAddress!.AbsolutePath);
        Assert.Equal(command.OrderId, sent.Context.CorrelationId);
        var shipment = sent.Context.Message;
        Assert.Equal(command.OrderId, shipment.OrderId);
        Assert.Equal(command.RecipientName, shipment.RecipientName);
        Assert.Equal(command.ShippingAddress, shipment.ShippingAddress);
        Assert.Equal(ChargePaymentConsumer.ArrangeShipmentCommandId(command.OrderId), shipment.CommandId);
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task Declined_MarksOrderFailedWithTheDeclineReason_AndSendsNothing()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Charge(command, ChargeStatus.Declined, "Amount exceeds the gateway's limit."));

        await host.DeliverAsync(command);

        var statusUpdate = Assert.Single(host.OrdersApi.Requests);
        Assert.Equal("Failed", StatusIn(statusUpdate));
        Assert.Equal("Amount exceeds the gateway's limit.", ReasonIn(statusUpdate));
        Assert.Empty(SentArrangeShipments(host));
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task StaleRedelivery_StatusUpdate422_IsAcknowledgedWithoutRetryOrArrangeShipment()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Charge(command, ChargeStatus.Approved));
        host.OrdersApi.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity));

        await host.DeliverAsync(command);

        Assert.Single(host.PaymentGateway.Requests);
        Assert.Single(host.OrdersApi.Requests);
        Assert.Empty(SentArrangeShipments(host));
        Assert.Empty(Faults(host));
        Assert.Empty(DeadLettered(host));
        Assert.Contains(host.Logs.Entries, e => e.EventId == MessagingLogEvents.StepAlreadyDone);
    }

    [Fact]
    public async Task SameMessageDeliveredTwice_UsesSameIdempotencyKey_AndNeitherDeliveryFaults()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Charge(command, ChargeStatus.Approved));

        await host.SendAsync(command);
        await host.SendAsync(command);
        await host.Harness.InactivityTask;

        // Both charges carry the same key, so the real gateway replays the first instead of
        // charging twice.
        Assert.Equal(2, host.PaymentGateway.Requests.Count);
        Assert.All(host.PaymentGateway.Requests, r => Assert.Equal(command.OrderId.ToString(), r.IdempotencyKey));

        // One ArrangeShipment per delivery at most, and both copies carry the same CommandId so
        // the shipping step can recognize the duplicate.
        var sent = SentArrangeShipments(host);
        Assert.Equal(2, sent.Count);
        Assert.Single(sent.Select(s => s.Context.Message.CommandId).Distinct());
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
        Assert.Single(SentArrangeShipments(host));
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
    public async Task PersistentGateway503_IsDeadLetteredOnceAfterRetriesAndDelayedRedeliveries()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        await host.DeliverAsync(command);

        var deliveries = 1 + WorkerTestSettings.DelayedRedeliveryIntervals.Length;
        var messageAttempts = 1 + WorkerConsumerPipeline.RetryLimit;
        Assert.Equal(deliveries * messageAttempts * (1 + WorkerTestSettings.HttpMaxRetryAttempts), host.PaymentGateway.Requests.Count);
        Assert.Empty(host.OrdersApi.Requests);
        Assert.Empty(SentArrangeShipments(host));
        Assert.Empty(host.Harness.Published.Select<Fault<ChargePayment>>().ToList());

        var alert = Assert.Single(DeadLettered(host));
        Assert.Contains(command.OrderId.ToString(), alert.Message);
        Assert.Contains("payment-queue", alert.Message);
        Assert.Contains(nameof(HttpRequestException), alert.Message);
        Assert.Contains($"{WorkerTestSettings.DelayedRedeliveryIntervals.Length} delayed redeliveries", alert.Message);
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
        Assert.Equal("PaymentCharged", StatusIn(Assert.Single(host.OrdersApi.Requests)));
        Assert.Single(SentArrangeShipments(host));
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
    public async Task FaultAfterTheSend_InMemoryOutboxDiscardsArrangeShipment()
    {
        var filter = new ThrowAfterConsumeFilter<ChargePaymentConsumer>();
        await using var host = await WorkerTestHost.StartAsync(consumer => consumer.UseFilter(filter));
        var command = NewCommand();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Charge(command, ChargeStatus.Approved));

        await host.DeliverAsync(command);

        var attempts = (1 + WorkerTestSettings.DelayedRedeliveryIntervals.Length) * (1 + WorkerConsumerPipeline.RetryLimit);
        Assert.Equal(attempts, filter.ConsumerCompletions);
        Assert.Empty(SentArrangeShipments(host));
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
        // Every path that logs: approval, decline, an already-done 422, and a dead-lettered
        // failure (whose exception is logged too), with every category captured at Debug.
        await using var host = await WorkerTestHost.StartAsync();
        var approved = NewCommand();
        var declined = NewCommand();
        var alreadyDone = NewCommand();
        var failing = NewCommand();
        host.PaymentGateway.Respond = (request, _, _) =>
        {
            var orderId = JsonDocument.Parse(request.Body).RootElement.GetProperty("orderId").GetGuid();
            return Task.FromResult(
                orderId == approved.OrderId || orderId == alreadyDone.OrderId ? Charge(approved with { OrderId = orderId }, ChargeStatus.Approved)
                : orderId == declined.OrderId ? Charge(declined, ChargeStatus.Declined, "Card declined by issuer.")
                : new HttpResponseMessage(HttpStatusCode.BadRequest));
        };
        host.OrdersApi.Respond = (request, _, _) => Task.FromResult(new HttpResponseMessage(
            request.Path.Contains(alreadyDone.OrderId.ToString()) ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.OK));

        foreach (var command in new[] { approved, declined, alreadyDone, failing })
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
    public void ChargePaymentToString_MasksTheToken()
    {
        var text = NewCommand().ToString();

        Assert.DoesNotContain(FullToken, text);
        Assert.Contains(PaymentMethodTokenMasking.Mask(FullToken)!, text);
    }

    private static ChargePayment NewCommand()
    {
        var orderId = Guid.NewGuid();
        return new ChargePayment(
            Guid.NewGuid(),
            orderId,
            59.97m,
            FullToken,
            "Ada Lovelace",
            "1 Analytical Engine Way");
    }

    private static HttpResponseMessage Charge(ChargePayment command, ChargeStatus status, string? declineReason = null) =>
        StubApiHandler.Json(HttpStatusCode.OK, new ChargeResult(
            Guid.NewGuid(),
            command.OrderId,
            status,
            command.Amount,
            PaymentMethodTokenMasking.Mask(command.PaymentMethodToken)!,
            declineReason));

    private static string? StatusIn(RecordedRequest request) =>
        JsonDocument.Parse(request.Body).RootElement.GetProperty("status").GetString();

    private static string? ReasonIn(RecordedRequest request) =>
        JsonDocument.Parse(request.Body).RootElement.GetProperty("reason").GetString();

    private static List<MassTransit.Testing.ISentMessage<ArrangeShipment>> SentArrangeShipments(WorkerTestHost host) =>
        host.Harness.Sent.Select<ArrangeShipment>().ToList();

    /// <summary>Deliveries whose consume ended in an exception. The harness records one entry per
    /// MessageId, so for a transient failure that went through delayed redelivery, assert on
    /// <see cref="DeadLettered"/> instead.</summary>
    private static List<MassTransit.Testing.IReceivedMessage<ChargePayment>> Faults(WorkerTestHost host) =>
        host.Harness.Consumed.Select<ChargePayment>(m => m.Exception is not null).ToList();

    private static List<LogEntry> DeadLettered(WorkerTestHost host) =>
        host.Logs.Entries.Where(e => e.EventId == MessagingLogEvents.MessageDeadLettered).ToList();
}
