using BuildingBlocks.Observability;
using Integration.EventBus.Events;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderFulfillment.Orchestrator.Messaging;

namespace OrderFulfillment.Orchestrator.Saga;

public enum StartDecision
{
    Started,

    /// <summary>An instance with this OrderId exists already, running or finished: a duplicate
    /// delivery. Never started twice.</summary>
    AlreadyStarted,

    /// <summary>RequiresReview = true: fulfillment waits for a reviewer's approval.</summary>
    RequiresReview,

    /// <summary>OrderCancelled, which the Service Bus router also sends to order-placed-trigger.
    /// Nothing raises it yet and the saga has no cancellation path.</summary>
    Ignored,
}

/// <summary>
/// Starts the saga for an OrderPlaced read from order-placed-trigger, with the OrderId as the
/// instance id, so there is at most one saga per order.
/// <para>
/// A duplicate delivery must not start a second instance. Scheduling an instance id that already
/// exists replaces it when it has finished (the extension's default overridable states are the
/// non-running ones), so the existing instance's status is checked first. Two deliveries racing
/// past that check: the second schedule fails while the first instance is pending or running, and
/// a re-check then finds it.
/// </para>
/// </summary>
public sealed class FulfillmentStarter(IOptions<FulfillmentOptions> options, ILogger<FulfillmentStarter> logger)
{
    public async Task<StartDecision> StartAsync(IOrchestrationGateway gateway, ReceivedEnvelope envelope, CancellationToken cancellationToken)
    {
        // The orchestration must be a child of the OrderPlaced message's trace: the Durable client
        // takes Activity.Current as the new instance's parent when it schedules it.
        using var trace = MessageTrace.ContinueIfDetached(envelope, "StartFulfillment");

        if (!envelope.Is<OrderPlaced>())
        {
            if (envelope.Is<OrderCancelled>())
            {
                logger.LogInformation("Ignoring OrderCancelled for order {OrderId}: the saga has no cancellation path yet.", envelope.CorrelationId);
                return StartDecision.Ignored;
            }

            // Thrown, so the message is retried and then dead-lettered where it can be inspected.
            throw new InvalidEnvelopeException($"order-placed-trigger only carries OrderPlaced; got {string.Join(",", envelope.MessageTypes)}.");
        }

        var order = envelope.MessageAs<OrderPlaced>();
        using var scope = logger.BeginOrderScope(order.OrderId);

        if (order.RequiresReview)
        {
            // Defense in depth: the router sends flagged orders nowhere (Milestone 3b), and an
            // approval publishes a fresh OrderPlaced with RequiresReview = false.
            logger.LogWarning(
                SagaLogEvents.FlaggedOrderIgnored,
                "FlaggedOrderIgnored: order {OrderId} requires review; not starting fulfillment.",
                order.OrderId);
            return StartDecision.RequiresReview;
        }

        var instanceId = order.OrderId.ToString();
        if (await gateway.GetStatusAsync(instanceId, cancellationToken) is { } existing)
        {
            LogDuplicate(order.OrderId, existing.ToString());
            return StartDecision.AlreadyStarted;
        }

        try
        {
            await gateway.ScheduleAsync(
                OrderFulfillmentSaga.Name,
                instanceId,
                FulfillmentInput.From(order, options.Value.ToTimeouts()),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (await gateway.GetStatusAsync(instanceId, cancellationToken) is not { } raced)
            {
                throw;
            }

            LogDuplicate(order.OrderId, raced.ToString());
            return StartDecision.AlreadyStarted;
        }

        logger.LogInformation("Scheduled {Orchestrator} instance {InstanceId} for order {OrderId}.", OrderFulfillmentSaga.Name, instanceId, order.OrderId);
        return StartDecision.Started;
    }

    private void LogDuplicate(Guid orderId, string status) =>
        logger.LogInformation(
            SagaLogEvents.DuplicateStartIgnored,
            "DuplicateStartIgnored: order {OrderId} already has a saga instance ({RuntimeStatus}).",
            orderId,
            status);
}
