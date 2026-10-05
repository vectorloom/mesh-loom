using BuildingBlocks.Observability;
using Integration.EventBus.Replies;
using Microsoft.DurableTask.Client;
using Microsoft.Extensions.Logging;
using OrderFulfillment.Orchestrator.Messaging;

namespace OrderFulfillment.Orchestrator.Saga;

/// <summary>
/// Turns a worker reply from fulfillment-replies into the external event the saga waits for
/// (<see cref="SagaEvents.ToEvent"/>), raised on the instance whose id is the reply's OrderId.
/// The OrderId comes from the reply itself, not the native CorrelationId, which MassTransit 8
/// doesn't set (docs/architecture.md section 2c).
/// <para>
/// A reply for an instance that doesn't exist or has finished is logged (ReplyDropped) and
/// dropped: a late reply after a timeout, or a redelivered duplicate. Compensation is idempotent
/// and keyed by OrderId, so whatever a late reply reports has already been undone or is about to
/// be. A reply for a running instance that is waiting for something else is buffered by Durable
/// Functions and never read, which is equally harmless.
/// </para>
/// </summary>
public sealed class ReplyRelay(ILogger<ReplyRelay> logger)
{
    private static readonly Type[] ReplyTypes =
    [
        typeof(InventoryReserved),
        typeof(InventoryReservationFailed),
        typeof(InventoryReleased),
        typeof(PaymentCharged),
        typeof(PaymentDeclined),
        typeof(PaymentRefunded),
        typeof(ShipmentArranged),
        typeof(ShipmentFailed),
        typeof(ShipmentCancelled),
    ];

    /// <returns>True if the event was raised, false if the reply was dropped.</returns>
    public async Task<bool> RelayAsync(IOrchestrationGateway gateway, ReceivedEnvelope envelope, CancellationToken cancellationToken)
    {
        // Raising the event under the reply's trace keeps the round trip (command, worker, reply)
        // in the order's trace: the reply carries the trace of the command it answers.
        using var trace = MessageTrace.ContinueIfDetached(envelope, "RelayFulfillmentReply");

        // Thrown for anything that isn't a reply, so it is retried and then dead-lettered where
        // it can be inspected.
        var type = ReplyTypes.FirstOrDefault(t => envelope.MessageTypes.Contains(MassTransitEnvelope.MessageTypeOf(t)))
            ?? throw new InvalidEnvelopeException($"fulfillment-replies only carries fulfillment replies; got {string.Join(",", envelope.MessageTypes)}.");
        var reply = (IFulfillmentReply)envelope.MessageAs(type);
        var (eventName, payload) = SagaEvents.ToEvent(reply);
        var instanceId = reply.OrderId.ToString();

        using var scope = logger.BeginOrderScope(reply.OrderId);

        var status = await gateway.GetStatusAsync(instanceId, cancellationToken);
        if (status is null or OrchestrationRuntimeStatus.Completed or OrchestrationRuntimeStatus.Failed or OrchestrationRuntimeStatus.Terminated)
        {
            logger.LogInformation(
                SagaLogEvents.ReplyDropped,
                "ReplyDropped: {ReplyType} for order {OrderId} (command {CommandId}) has no running saga ({RuntimeStatus}).",
                type.Name,
                reply.OrderId,
                reply.CommandId,
                status?.ToString() ?? "no instance");
            return false;
        }

        await gateway.RaiseEventAsync(instanceId, eventName, payload, cancellationToken);
        logger.LogInformation(
            "Raised {EventName} on order {OrderId}'s saga from {ReplyType} (command {CommandId}).",
            eventName,
            reply.OrderId,
            type.Name,
            reply.CommandId);
        return true;
    }
}
