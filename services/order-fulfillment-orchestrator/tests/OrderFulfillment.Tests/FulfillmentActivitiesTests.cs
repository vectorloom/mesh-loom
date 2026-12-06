using BuildingBlocks.Observability;
using Integration.EventBus;
using Integration.EventBus.Commands;
using MeshLoom.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using OrderFulfillment.Orchestrator.Clients;
using OrderFulfillment.Orchestrator.Messaging;
using OrderFulfillment.Orchestrator.Saga;

namespace OrderFulfillment.Tests;

/// <summary>
/// The send activities (Milestone 4b): each command goes to its queue with a deterministic
/// CommandId, and forward commands expire with their step's reply timeout while compensations
/// never expire.
/// </summary>
public sealed class FulfillmentActivitiesTests
{
    private static readonly SagaTimeouts Timeouts = new(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(9), Inventory: TimeSpan.FromMinutes(3), Payment: TimeSpan.FromSeconds(20));

    private readonly RecordingSender _sender = new();

    [Fact]
    public async Task ForwardCommands_ExpireWithTheirStepsTimeout()
    {
        var activities = Activities();
        var input = Input();

        await activities.SendReserveInventoryAsync(input, CancellationToken.None);
        await activities.SendChargePaymentAsync(input, CancellationToken.None);
        await activities.SendArrangeShipmentAsync(input, CancellationToken.None);

        Assert.Collection(
            _sender.Sent,
            sent => AssertSent<ReserveInventory>(sent, "inventory-queue", input.OrderId, TimeSpan.FromMinutes(3)),
            sent =>
            {
                AssertSent<ChargePayment>(sent, "payment-queue", input.OrderId, TimeSpan.FromSeconds(20));
                Assert.Null(((ChargePayment)sent.Command).PaymentMethodToken); // fetched just in time (Milestone 4b)
            },
            sent => AssertSent<ArrangeShipment>(sent, "shipping-queue", input.OrderId, TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public async Task Compensations_NeverExpire()
    {
        var activities = Activities();
        var orderId = Guid.NewGuid();

        await activities.SendRefundPaymentAsync(orderId, CancellationToken.None);
        await activities.SendReleaseInventoryAsync(orderId, CancellationToken.None);
        await activities.SendCancelShipmentAsync(orderId, CancellationToken.None);

        Assert.Collection(
            _sender.Sent,
            sent => AssertSent<RefundPayment>(sent, "payment-queue", orderId, null),
            sent => AssertSent<ReleaseInventory>(sent, "inventory-queue", orderId, null),
            sent => AssertSent<CancelShipment>(sent, "shipping-queue", orderId, null));
    }

    /// <summary>Milestone 5: the tracking number and the reason code reach Orders.Api's body.</summary>
    [Fact]
    public async Task UpdateOrderStatus_SendsTheTrackingNumberAndReasonCode()
    {
        var handler = new MeshLoom.Testing.Workers.StubApiHandler();
        var activities = new FulfillmentActivities(
            _sender,
            new OrdersApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://orders-api/") }),
            NullLogger<FulfillmentActivities>.Instance);
        var orderId = Guid.NewGuid();

        Assert.True(await activities.UpdateOrderStatusAsync(new OrderStatusChange(orderId, "Shipped", "Tracking number FSC1.", "FSC1"), CancellationToken.None));
        Assert.True(await activities.UpdateOrderStatusAsync(new OrderStatusChange(orderId, "Compensated", "Declined: limit", StatusReasonCode: "PaymentDeclined"), CancellationToken.None));

        Assert.Collection(
            handler.Requests,
            shipped =>
            {
                Assert.Equal($"/v1/internal/orders/{orderId}/status", shipped.Path);
                Assert.Contains("\"trackingNumber\":\"FSC1\"", shipped.Body);
            },
            compensated => Assert.Contains("\"statusReasonCode\":\"PaymentDeclined\"", compensated.Body));
    }

    /// <summary>Milestone 7b: the completed order goes to erp-queue with no time-to-live (nothing
    /// waits for it, so it must not expire with a step's timeout), carries no address or token,
    /// and erp.submissions records it as sent.</summary>
    [Fact]
    public async Task SubmitOrderToErp_GoesToTheErpQueue_NeverExpires_AndCarriesNoAddressOrToken()
    {
        using var metrics = new MetricCapture(BusinessMetrics.MeterName);
        var orderId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var orderedAt = new DateTimeOffset(2026, 11, 29, 22, 15, 0, TimeSpan.Zero);
        var completedAt = orderedAt.AddMinutes(3);

        await Activities().SendSubmitOrderToErpAsync(
            new ErpSubmission(orderId, "customer-1", "Ada Lovelace", 59.97m, orderedAt, completedAt, [new FulfillmentLine(productId, 3, 19.99m)]),
            CancellationToken.None);

        var sent = Assert.Single(_sender.Sent);
        AssertSent<SubmitOrderToErp>(sent, "erp-queue", orderId, ttl: null);
        var command = (SubmitOrderToErp)sent.Command;
        Assert.Equal(orderId, command.OrderId);
        Assert.Equal("customer-1", command.CustomerId);
        Assert.Equal("Ada Lovelace", command.CustomerName);
        Assert.Equal(59.97m, command.TotalAmount);
        Assert.Equal(orderedAt, command.OrderedAtUtc);
        Assert.Equal(completedAt, command.CompletedAtUtc);
        Assert.Equal([new SubmitOrderToErpLine(productId, 3, 19.99m)], command.Lines);

        var json = System.Text.Json.JsonSerializer.Serialize(command);
        Assert.DoesNotContain("Address", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Token", json, StringComparison.OrdinalIgnoreCase);

        Assert.Equal([(BusinessMetrics.ErpSubmissionsName, 1.0, "outcome=sent")], ErpMeasurements(metrics));
    }

    /// <summary>A send that throws records nothing (Durable retries it); only the saga's
    /// not-sent activity, after the last retry, records not_sent.</summary>
    [Fact]
    public async Task ErpSubmissions_RecordsNotSent_OnlyFromTheNotSentActivity()
    {
        using var metrics = new MetricCapture(BusinessMetrics.MeterName);
        var failing = new FulfillmentActivities(new FailingSender(), new OrdersApiClient(new HttpClient()), NullLogger<FulfillmentActivities>.Instance);
        var submission = new ErpSubmission(Guid.NewGuid(), "customer-1", "Ada Lovelace", 1m, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, []);

        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.SendSubmitOrderToErpAsync(submission, CancellationToken.None));
        Assert.Empty(ErpMeasurements(metrics));

        failing.RecordErpNotSent(submission.OrderId);

        Assert.Equal([(BusinessMetrics.ErpSubmissionsName, 1.0, "outcome=not_sent")], ErpMeasurements(metrics));
    }

    private static List<(string Name, double Value, string Tags)> ErpMeasurements(MetricCapture metrics) =>
        metrics.Measurements.Where(m => m.Name == BusinessMetrics.ErpSubmissionsName).ToList();

    private static void AssertSent<T>((string Queue, IIntegrationCommand Command, Guid CorrelationId, TimeSpan? Ttl) sent, string queue, Guid orderId, TimeSpan? ttl)
        where T : IIntegrationCommand
    {
        Assert.Equal(queue, sent.Queue);
        Assert.IsType<T>(sent.Command);
        Assert.Equal(CommandIds.For<T>(orderId), sent.Command.CommandId);
        Assert.Equal(orderId, sent.CorrelationId);
        Assert.Equal(ttl, sent.Ttl);
    }

    private FulfillmentActivities Activities() =>
        new(_sender, new OrdersApiClient(new HttpClient()), NullLogger<FulfillmentActivities>.Instance);

    private static FulfillmentInput Input() => new(
        Guid.NewGuid(),
        "customer-1",
        59.97m,
        [new FulfillmentLine(Guid.NewGuid(), 3)],
        "Ada Lovelace",
        "1 Analytical Engine Way",
        Timeouts);

    private sealed class RecordingSender : ICommandSender
    {
        public List<(string Queue, IIntegrationCommand Command, Guid CorrelationId, TimeSpan? Ttl)> Sent { get; } = [];

        public Task SendAsync<T>(string queueName, T command, Guid correlationId, TimeSpan? timeToLive, CancellationToken cancellationToken)
            where T : IIntegrationCommand
        {
            Sent.Add((queueName, command, correlationId, timeToLive));
            return Task.CompletedTask;
        }
    }

    private sealed class FailingSender : ICommandSender
    {
        public Task SendAsync<T>(string queueName, T command, Guid correlationId, TimeSpan? timeToLive, CancellationToken cancellationToken)
            where T : IIntegrationCommand => throw new InvalidOperationException("Service Bus is unreachable.");
    }
}
