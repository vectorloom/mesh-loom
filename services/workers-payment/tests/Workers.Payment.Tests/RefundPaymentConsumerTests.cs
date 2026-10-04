using System.Net;
using BuildingBlocks.Messaging.Workers;
using FakePaymentGateway.Contracts;
using Integration.EventBus.Commands;
using Integration.EventBus.Replies;
using MeshLoom.Testing.Workers;
using Workers.Payment.Consumers;

namespace Workers.Payment.Tests;

/// <summary>
/// RefundPaymentConsumer, the saga's payment compensation: one call keyed by OrderId
/// (POST /v1/charges/by-order/{orderId}/refund, Milestone 4b), never a re-POSTed charge, and a
/// successful reply whether a charge was refunded or the order was voided.
/// </summary>
public class RefundPaymentConsumerTests
{
    [Fact]
    public async Task ChargedOrder_IsRefundedByOrder_AndRepliedPaymentRefunded()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        var chargeId = Guid.NewGuid();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Result(command.OrderId, voided: false, chargeId));

        await host.DeliverAsync(command);

        var refund = Assert.Single(host.PaymentGateway.Requests);
        Assert.Equal(HttpMethod.Post, refund.Method);
        Assert.Equal($"/v1/charges/by-order/{command.OrderId}/refund", refund.Path);
        Assert.Equal(WorkerTestSettings.ApiKey, refund.ApiKey);
        Assert.Equal(RefundPaymentConsumer.RefundIdempotencyKey(command.OrderId), refund.IdempotencyKey);
        Assert.DoesNotContain(host.PaymentGateway.Requests, r => r.Path == "/v1/charges");

        var reply = Assert.Single(host.Harness.Sent.Select<PaymentRefunded>().ToList());
        Assert.Equal("/fulfillment-replies", reply.Context.DestinationAddress!.AbsolutePath);
        Assert.Equal(command.OrderId, reply.Context.CorrelationId);
        Assert.Equal(command.CommandId, reply.Context.Message.CommandId);
        Assert.Equal([chargeId], reply.Context.Message.RefundedChargeIds);
    }

    [Fact]
    public async Task OrderNeverCharged_IsVoided_AndRepliedWithNoChargeIds()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Result(command.OrderId, voided: true));

        await host.DeliverAsync(command);

        Assert.Single(host.PaymentGateway.Requests);
        var reply = Assert.Single(host.Harness.Sent.Select<PaymentRefunded>().ToList());
        Assert.Empty(reply.Context.Message.RefundedChargeIds);
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task SameCommandTwice_UsesTheSameIdempotencyKey()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = NewCommand();
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Result(command.OrderId, voided: true));

        await host.SendAsync(command);
        await host.SendAsync(command);
        await host.Harness.InactivityTask;

        Assert.Equal(2, host.PaymentGateway.Requests.Count);
        Assert.Single(host.PaymentGateway.Requests.Select(r => r.IdempotencyKey).Distinct());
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
        host.PaymentGateway.Respond = (_, _, _) => Task.FromResult(Result(command.OrderId, voided: true));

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

    private static HttpResponseMessage Result(Guid orderId, bool voided, params Guid[] refunded) =>
        StubApiHandler.Json(HttpStatusCode.OK, new OrderRefundResult(orderId, voided, refunded));

    private static List<LogEntry> DeadLettered(WorkerTestHost host) =>
        host.Logs.Entries.Where(e => e.EventId == MessagingLogEvents.MessageDeadLettered).ToList();
}
