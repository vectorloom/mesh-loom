using BuildingBlocks.Observability;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace BuildingBlocks.Messaging.Workers;

/// <summary>
/// Outermost filter on a worker endpoint, outside both the delayed redelivery and the in-process
/// retry (see <see cref="WorkerConsumerPipeline"/>): an exception that reaches it has exhausted
/// both stages, or skipped them as non-transient. The endpoint uses Service Bus native
/// dead-lettering (ConfigureDeadLetterQueueErrorTransport), so that is exactly the moment
/// MassTransit moves the message to the queue's $DeadLetterQueue. This logs the distinct,
/// alertable MessageDeadLettered event first, then rethrows.
/// <para>
/// A failure that a delayed redelivery will retry never gets here: the redelivery filter
/// schedules the copy and completes the current delivery. A shutdown cancellation is not logged
/// either: MassTransit abandons that message's lock instead, and Service Bus redelivers it. The
/// queue's MaxDeliveryCount (Config.json: 5) covers the other redelivery path, a worker crash or
/// lost lock mid-message. After that many deliveries Service Bus dead-letters natively, and the
/// DeliveryCount on this event shows how close a message got.
/// </para>
/// <para>
/// Milestone 6: being the outermost filter that knows the OrderId, it also tags MassTransit's
/// consume span with order.id, for every worker consumer.
/// </para>
/// </summary>
public sealed class DeadLetterAlertFilter(
    ILogger logger,
    string queueName,
    int maxDeliveryCount,
    Func<ConsumeContext, Guid?> orderIdOf) : IFilter<ConsumeContext>
{
    public async Task Send(ConsumeContext context, IPipe<ConsumeContext> next)
    {
        if ((orderIdOf(context) ?? context.CorrelationId) is { } orderId)
        {
            MeshLoomTelemetry.TagOrder(orderId);
        }

        try
        {
            await next.Send(context);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            int? deliveryCount = context.ReceiveContext.TryGetPayload<ServiceBusMessageContext>(out var serviceBusContext)
                ? serviceBusContext.DeliveryCount
                : null;

            logger.LogError(
                MessagingLogEvents.MessageDeadLettered,
                ex,
                "MessageDeadLettered: message {MessageId} for order {OrderId} on {Queue} failed with {ExceptionType} after in-process retries and {RedeliveryCount} delayed redeliveries and is moving to the dead-letter queue (delivery {DeliveryCount} of max {MaxDeliveryCount}).",
                context.MessageId,
                orderIdOf(context) ?? context.CorrelationId,
                queueName,
                ex.GetType().Name,
                context.GetRedeliveryCount(),
                deliveryCount,
                maxDeliveryCount);
            BusinessMetrics.MessageDeadLettered(queueName);
            throw;
        }
    }

    public void Probe(ProbeContext context) => context.CreateFilterScope("deadLetterAlert");
}
