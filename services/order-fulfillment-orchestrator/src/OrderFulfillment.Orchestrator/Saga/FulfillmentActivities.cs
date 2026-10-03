using Integration.EventBus.Commands;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using OrderFulfillment.Orchestrator.Clients;
using OrderFulfillment.Orchestrator.Messaging;

namespace OrderFulfillment.Orchestrator.Saga;

/// <summary>
/// The saga's activities: all of its I/O. Each send activity builds one command with a
/// deterministic CommandId (<see cref="CommandIds"/>) and sends it, in MassTransit's envelope, to
/// the worker's queue with CorrelationId = OrderId. A retried activity therefore re-sends an
/// identical command, and the worker's own idempotency (keyed by OrderId) makes the repeat
/// harmless.
/// </summary>
public sealed class FulfillmentActivities(
    ICommandSender commandSender,
    OrdersApiClient ordersApi,
    ILogger<FulfillmentActivities> logger)
{
    public const string SendReserveInventory = nameof(SendReserveInventory);
    public const string SendChargePayment = nameof(SendChargePayment);
    public const string SendArrangeShipment = nameof(SendArrangeShipment);
    public const string SendReleaseInventory = nameof(SendReleaseInventory);
    public const string SendRefundPayment = nameof(SendRefundPayment);
    public const string UpdateOrderStatus = nameof(UpdateOrderStatus);

    [Function(SendReserveInventory)]
    public Task SendReserveInventoryAsync([ActivityTrigger] FulfillmentInput input, CancellationToken cancellationToken) =>
        SendAsync(
            ReserveInventory.QueueName,
            new ReserveInventory(
                CommandIds.For<ReserveInventory>(input.OrderId),
                input.OrderId,
                input.Lines.Select(line => new ReserveInventoryLine(line.ProductId, line.Quantity)).ToList()),
            input.OrderId,
            cancellationToken);

    [Function(SendChargePayment)]
    public Task SendChargePaymentAsync([ActivityTrigger] FulfillmentInput input, CancellationToken cancellationToken) =>
        SendAsync(
            ChargePayment.QueueName,
            new ChargePayment(
                CommandIds.For<ChargePayment>(input.OrderId),
                input.OrderId,
                input.TotalAmount,
                input.PaymentMethodToken!,
                input.RecipientName!,
                input.ShippingAddress!),
            input.OrderId,
            cancellationToken);

    [Function(SendArrangeShipment)]
    public Task SendArrangeShipmentAsync([ActivityTrigger] FulfillmentInput input, CancellationToken cancellationToken) =>
        SendAsync(
            ArrangeShipment.QueueName,
            new ArrangeShipment(CommandIds.For<ArrangeShipment>(input.OrderId), input.OrderId, input.RecipientName!, input.ShippingAddress!),
            input.OrderId,
            cancellationToken);

    [Function(SendReleaseInventory)]
    public Task SendReleaseInventoryAsync([ActivityTrigger] Guid orderId, CancellationToken cancellationToken) =>
        SendAsync(ReleaseInventory.QueueName, new ReleaseInventory(CommandIds.For<ReleaseInventory>(orderId), orderId), orderId, cancellationToken);

    [Function(SendRefundPayment)]
    public Task SendRefundPaymentAsync([ActivityTrigger] Guid orderId, CancellationToken cancellationToken) =>
        SendAsync(RefundPayment.QueueName, new RefundPayment(CommandIds.For<RefundPayment>(orderId), orderId), orderId, cancellationToken);

    [Function(UpdateOrderStatus)]
    public Task<bool> UpdateOrderStatusAsync([ActivityTrigger] OrderStatusChange change, CancellationToken cancellationToken) =>
        ordersApi.UpdateStatusAsync(change.OrderId, change.Status, change.Reason, cancellationToken);

    private async Task SendAsync<T>(string queueName, T command, Guid orderId, CancellationToken cancellationToken)
        where T : Integration.EventBus.IIntegrationCommand
    {
        await commandSender.SendAsync(queueName, command, orderId, cancellationToken);

        // Never the command itself: ChargePayment carries the payment token.
        logger.LogInformation(
            "Sent {CommandType} {CommandId} for order {OrderId} to {Queue}.",
            typeof(T).Name,
            command.CommandId,
            orderId,
            queueName);
    }
}
