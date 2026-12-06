using System.Diagnostics;
using BuildingBlocks.Observability;
using Integration.EventBus.Commands;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using OrderFulfillment.Orchestrator.Clients;
using OrderFulfillment.Orchestrator.Messaging;

namespace OrderFulfillment.Orchestrator.Saga;

/// <summary>
/// The saga's activities: all of its I/O. Each send activity builds one command with a
/// deterministic CommandId (<see cref="CommandIds"/>) and sends it, in MassTransit's envelope, to
/// the worker's queue with CorrelationId = OrderId. Forward commands carry a time-to-live equal to
/// the step's reply timeout (Milestone 4b); compensations don't expire. A retried activity therefore re-sends an
/// identical command, and the worker's own idempotency (keyed by OrderId) makes the repeat
/// harmless.
/// <para>
/// Telemetry (Milestone 6): each activity runs in the Durable host's activity span, in the
/// order's trace. A send gets a producer span of its own, which the command carries as its trace
/// context, so the worker's consume (and its reply) continue the order's trace. Spans and logs
/// carry the OrderId. None of this is in the orchestrator function, which must stay deterministic.
/// </para>
/// </summary>
public sealed class FulfillmentActivities(
    ICommandSender commandSender,
    OrdersApiClient ordersApi,
    ILogger<FulfillmentActivities> logger,
    TimeProvider? clock = null)
{
    public const string SendReserveInventory = nameof(SendReserveInventory);
    public const string SendChargePayment = nameof(SendChargePayment);
    public const string SendArrangeShipment = nameof(SendArrangeShipment);
    public const string SendReleaseInventory = nameof(SendReleaseInventory);
    public const string SendRefundPayment = nameof(SendRefundPayment);
    public const string SendCancelShipment = nameof(SendCancelShipment);
    public const string UpdateOrderStatus = nameof(UpdateOrderStatus);
    public const string SendSubmitOrderToErp = nameof(SendSubmitOrderToErp);
    public const string RecordErpSubmissionNotSent = nameof(RecordErpSubmissionNotSent);

    [Function(SendReserveInventory)]
    public Task SendReserveInventoryAsync([ActivityTrigger] FulfillmentInput input, CancellationToken cancellationToken) =>
        SendAsync(
            ReserveInventory.QueueName,
            new ReserveInventory(
                CommandIds.For<ReserveInventory>(input.OrderId),
                input.OrderId,
                input.Lines.Select(line => new ReserveInventoryLine(line.ProductId, line.Quantity)).ToList()),
            input.OrderId,
            input.Timeouts.ForInventory,
            cancellationToken);

    [Function(SendChargePayment)]
    public Task SendChargePaymentAsync([ActivityTrigger] FulfillmentInput input, CancellationToken cancellationToken) =>
        SendAsync(
            ChargePayment.QueueName,
            new ChargePayment(
                CommandIds.For<ChargePayment>(input.OrderId),
                input.OrderId,
                input.TotalAmount,
                PaymentMethodToken: null, // Workers.Payment fetches it just in time (Milestone 4b)
                input.RecipientName!,
                input.ShippingAddress!),
            input.OrderId,
            input.Timeouts.ForPayment,
            cancellationToken);

    [Function(SendArrangeShipment)]
    public Task SendArrangeShipmentAsync([ActivityTrigger] FulfillmentInput input, CancellationToken cancellationToken) =>
        SendAsync(
            ArrangeShipment.QueueName,
            new ArrangeShipment(CommandIds.For<ArrangeShipment>(input.OrderId), input.OrderId, input.RecipientName!, input.ShippingAddress!),
            input.OrderId,
            input.Timeouts.ForShipment,
            cancellationToken);

    [Function(SendReleaseInventory)]
    public Task SendReleaseInventoryAsync([ActivityTrigger] Guid orderId, CancellationToken cancellationToken) =>
        SendAsync(ReleaseInventory.QueueName, new ReleaseInventory(CommandIds.For<ReleaseInventory>(orderId), orderId), orderId, timeToLive: null, cancellationToken);

    [Function(SendRefundPayment)]
    public Task SendRefundPaymentAsync([ActivityTrigger] Guid orderId, CancellationToken cancellationToken) =>
        SendAsync(RefundPayment.QueueName, new RefundPayment(CommandIds.For<RefundPayment>(orderId), orderId), orderId, timeToLive: null, cancellationToken);

    [Function(SendCancelShipment)]
    public Task SendCancelShipmentAsync([ActivityTrigger] Guid orderId, CancellationToken cancellationToken) =>
        SendAsync(CancelShipment.QueueName, new CancelShipment(CommandIds.For<CancelShipment>(orderId), orderId), orderId, timeToLive: null, cancellationToken);

    /// <summary>
    /// Milestone 7b: a completed order to the ERP (erp-queue), fire and forget. No time-to-live:
    /// unlike a forward command, nothing waits for it, so it must not expire with a step's
    /// timeout. Data-minimized: no address, no token. Records erp.submissions (sent) once sent.
    /// </summary>
    [Function(SendSubmitOrderToErp)]
    public async Task SendSubmitOrderToErpAsync([ActivityTrigger] ErpSubmission submission, CancellationToken cancellationToken)
    {
        await SendAsync(
            SubmitOrderToErp.QueueName,
            new SubmitOrderToErp(
                CommandIds.For<SubmitOrderToErp>(submission.OrderId),
                submission.OrderId,
                submission.CustomerId,
                submission.CustomerName,
                submission.TotalAmount,
                submission.OrderedAtUtc,
                submission.CompletedAtUtc,
                submission.Lines.Select(line => new SubmitOrderToErpLine(line.ProductId, line.Quantity, line.UnitPrice)).ToList()),
            submission.OrderId,
            timeToLive: null,
            cancellationToken);
        BusinessMetrics.ErpSubmission(sent: true);
    }

    /// <summary>Milestone 7b: erp.submissions (not_sent), called by the saga after
    /// <see cref="SendSubmitOrderToErp"/> failed its retries, so the metric is recorded in an
    /// activity and never by the replaying orchestrator function.</summary>
    [Function(RecordErpSubmissionNotSent)]
    public void RecordErpNotSent([ActivityTrigger] Guid orderId)
    {
        using var scope = logger.BeginOrderScope(orderId);
        BusinessMetrics.ErpSubmission(sent: false);
    }

    [Function(UpdateOrderStatus)]
    public async Task<bool> UpdateOrderStatusAsync([ActivityTrigger] OrderStatusChange change, CancellationToken cancellationToken)
    {
        using var scope = logger.BeginOrderScope(change.OrderId);
        Activity.Current?.SetTag("order.status", change.Status);
        var applied = await ordersApi.UpdateStatusAsync(change, cancellationToken);

        // The saga's final status update records the business metrics: here, in an activity,
        // because the orchestrator function replays and must not record anything itself. An
        // activity that throws is retried and records nothing; this line runs once it succeeds.
        if (change.SagaStartedAtUtc is { } startedAt)
        {
            RecordSagaEnding(change, (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime - startedAt);
        }

        return applied;
    }

    /// <summary>The business metrics for a saga's final status (Milestone 6).</summary>
    public static void RecordSagaEnding(OrderStatusChange change, TimeSpan duration)
    {
        BusinessMetrics.SagaFinished(change.Status, duration);
        if (change.TimedOutStep is { } step)
        {
            BusinessMetrics.SagaStepTimedOut(step);
        }

        if (change.CompensationFailed)
        {
            BusinessMetrics.SagaCompensationFailed();
        }
    }

    private async Task SendAsync<T>(string queueName, T command, Guid orderId, TimeSpan? timeToLive, CancellationToken cancellationToken)
        where T : Integration.EventBus.IIntegrationCommand
    {
        using var scope = logger.BeginOrderScope(orderId);
        using (var send = MeshLoomTelemetry.ActivitySource.StartActivity($"{queueName} send", ActivityKind.Producer))
        {
            send?.SetTag("messaging.system", "servicebus");
            send?.SetTag("messaging.operation.type", "send");
            send?.SetTag("messaging.destination.name", queueName);
            send?.SetTag("messaging.message.id", command.CommandId.ToString());
            send?.SetTag("meshloom.command", typeof(T).Name);
            send?.SetTag(MeshLoomTelemetry.OrderIdTag, orderId.ToString());
            await commandSender.SendAsync(queueName, command, orderId, timeToLive, cancellationToken);
        }

        // Never the command itself: ChargePayment carries the payment token.
        logger.LogInformation(
            "Sent {CommandType} {CommandId} for order {OrderId} to {Queue}.",
            typeof(T).Name,
            command.CommandId,
            orderId,
            queueName);
    }
}
