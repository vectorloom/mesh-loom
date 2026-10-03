using System.Net;
using BuildingBlocks.Messaging.Workers;
using FakePaymentGateway.Contracts;
using Integration.EventBus.Commands;
using Integration.EventBus.Replies;
using MeshLoom.Testing.Workers;
using Workers.Payment.Consumers;

namespace Workers.Payment.Tests;

/// <summary>
/// RefundPaymentConsumer, the saga's payment compensation (Milestone 4): keyed by OrderId through
/// GET /v1/charges?orderId=, never by re-POSTing a charge, and a successful no-op when there is
/// nothing to refund.
/// </summary>
public class RefundPaymentConsumerTests
{
    [Fact]
    public async Task ApprovedCharge_IsLookedUpByOrderId_RefundedOncePerCharge_AndRepliedPaymentRefunded()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var chargeId = Guid.NewGuid();
        host.PaymentGateway.Respond = (request, _, _) => Task.FromResult(request.Method == HttpMethod.Get
            ? Charges(Charge(command.OrderId, chargeId, ChargeStatus.Approved))
            : StubApiHandler.Json(HttpStatusCode.OK, new RefundResult(Guid.NewGuid(), chargeId, 59.97m, ChargeStatus.Refunded)));

        await host.DeliverAsync(command);

        Assert.Collection(
            host.PaymentGateway.Requests,
            lookup =>
            {
                Assert.Equal(HttpMethod.Get, lookup.Method);
                Assert.Equal("/v1/charges", lookup.Path);
                Assert.Equal(WorkerTestSettings.ApiKey, lookup.ApiKey);
            },
            refund =>
            {
                Assert.Equal(HttpMethod.Post, refund.Method);
                Assert.Equal($"/v1/charges/{chargeId}/refund", refund.Path);
                Assert.Equal(WorkerTestSettings.ApiKey, refund.ApiKey);
                Assert.Equal(RefundPaymentConsumer.RefundIdempotencyKey(chargeId), refund.IdempotencyKey);
            });
        Assert.DoesNotContain(host.PaymentGateway.Requests, r => r.Method == HttpMethod.Post && r.Path == "/v1/charges");

        var reply = Assert.Single(host.Harness.Sent.Select<PaymentRefunded>().ToList());
        Assert.Equal("/fulfillment-replies", reply.Context.DestinationAddress!.AbsolutePath);
        Assert.Equal(command.OrderId, reply.Context.CorrelationId);
        Assert.Equal(command.CommandId, reply.Context.Message.CommandId);
        Assert.Equal([chargeId], reply.Context.Message.RefundedChargeIds);
    }

    [Fact]
    public async Task OrderNeverCharged_IsASuccessfulNoOp_WithNoChargeIds()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Charges());

        await host.DeliverAsync(command);

        Assert.Single(host.PaymentGateway.Requests); // the lookup, and nothing else
        var reply = Assert.Single(host.Harness.Sent.Select<PaymentRefunded>().ToList());
        Assert.Empty(reply.Context.Message.RefundedChargeIds);
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task DeclinedAndAlreadyRefundedCharges_AreNotRefundedAgain()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var refundedEarlier = Guid.NewGuid();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Charges(
            Charge(command.OrderId, Guid.NewGuid(), ChargeStatus.Declined),
            Charge(command.OrderId, refundedEarlier, ChargeStatus.Refunded)));

        await host.DeliverAsync(command);

        Assert.Single(host.PaymentGateway.Requests);
        var reply = Assert.Single(host.Harness.Sent.Select<PaymentRefunded>().ToList());
        Assert.Equal([refundedEarlier], reply.Context.Message.RefundedChargeIds);
    }

    [Fact]
    public async Task SameCommandTwice_UsesTheSameRefundIdempotencyKey()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var chargeId = Guid.NewGuid();
        host.PaymentGateway.Respond = (request, _, _) => Task.FromResult(request.Method == HttpMethod.Get
            ? Charges(Charge(command.OrderId, chargeId, ChargeStatus.Approved))
            : StubApiHandler.Json(HttpStatusCode.OK, new RefundResult(Guid.NewGuid(), chargeId, 59.97m, ChargeStatus.Refunded)));

        await host.SendAsync(command);
        await host.SendAsync(command);
        await host.Harness.InactivityTask;

        var refunds = host.PaymentGateway.Requests.Where(r => r.Method == HttpMethod.Post).ToList();
        Assert.Equal(2, refunds.Count);
        Assert.Single(refunds.Select(r => r.IdempotencyKey).Distinct());
        Assert.Equal(2, host.Harness.Sent.Select<PaymentRefunded>().Count());
    }

    [Fact]
    public async Task PersistentGatewayFailure_IsDeadLetteredOnce_WithoutAReply()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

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
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Charges());

        await host.DeliverAsync(command);

        var consumerLines = host.Logs.Entries.Where(e => e.Category == typeof(RefundPaymentConsumer).FullName).ToList();
        Assert.NotEmpty(consumerLines);
        Assert.All(consumerLines, e => Assert.Equal(command.OrderId, e.ScopeValue("OrderId")));
    }

    private static RefundPayment NewCommand()
    {
        var orderId = Guid.NewGuid();
        return new RefundPayment(CommandIds.For<RefundPayment>(orderId), orderId);
    }

    private static ChargeResult Charge(Guid orderId, Guid chargeId, ChargeStatus status) =>
        new(chargeId, orderId, status, 59.97m, "************4242", status == ChargeStatus.Declined ? "Card declined by issuer." : null);

    private static HttpResponseMessage Charges(params ChargeResult[] charges) =>
        StubApiHandler.Json(HttpStatusCode.OK, charges);

    private static List<LogEntry> DeadLettered(WorkerTestHost host) =>
        host.Logs.Entries.Where(e => e.EventId == MessagingLogEvents.MessageDeadLettered).ToList();
}
