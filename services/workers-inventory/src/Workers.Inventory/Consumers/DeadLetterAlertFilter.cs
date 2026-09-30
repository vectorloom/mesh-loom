using Integration.EventBus.Events;
using MassTransit;

namespace Workers.Inventory.Consumers;

/// <summary>
/// Outermost filter on the order-placed-trigger endpoint, outside UseMessageRetry: an exception
/// that reaches it has exhausted (or skipped, if non-transient) the in-process retries. The
/// endpoint uses Service Bus native dead-lettering (ConfigureDeadLetterQueueErrorTransport), so
/// that is exactly the moment MassTransit moves the message to the queue's $DeadLetterQueue.
/// This logs the distinct, alertable MessageDeadLettered event first, then rethrows.
/// <para>
/// A shutdown cancellation is not logged: MassTransit abandons that message's lock instead, and
/// Service Bus redelivers it. The queue's MaxDeliveryCount (Config.json: 5) covers the other
/// redelivery path, a worker crash or lost lock mid-message. After that many deliveries Service
/// Bus dead-letters natively, and the DeliveryCount on this event shows how close a message got.
/// </para>
/// </summary>
public sealed class DeadLetterAlertFilter(ILogger logger, string queueName, int maxDeliveryCount) : IFilter<ConsumeContext>
{
    public async Task Send(ConsumeContext context, IPipe<ConsumeContext> next)
    {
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
            Guid? orderId = context.TryGetMessage<OrderPlaced>(out var orderPlaced)
                ? orderPlaced.Message.OrderId
                : context.CorrelationId;

            logger.LogError(
                WorkerLogEvents.MessageDeadLettered,
                ex,
                "MessageDeadLettered: message {MessageId} for order {OrderId} on {Queue} failed with {ExceptionType} after in-process retries and is moving to the dead-letter queue (delivery {DeliveryCount} of max {MaxDeliveryCount}).",
                context.MessageId,
                orderId,
                queueName,
                ex.GetType().Name,
                deliveryCount,
                maxDeliveryCount);
            throw;
        }
    }

    public void Probe(ProbeContext context) => context.CreateFilterScope("deadLetterAlert");
}
