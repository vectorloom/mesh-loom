using MassTransit;

namespace Integration.EventBus.Replies;

public static class ConsumeContextReplyExtensions
{
    /// <summary>
    /// Sends <paramref name="reply"/> to the saga's "fulfillment-replies" queue with CorrelationId
    /// = OrderId. Send, never publish (topic operations hang on the Service Bus emulator). Called
    /// from a worker consumer, so it goes through that endpoint's in-memory outbox and only leaves
    /// if the consumer completes.
    /// </summary>
    public static async Task SendFulfillmentReply<TReply>(this ConsumeContext context, TReply reply)
        where TReply : class, IFulfillmentReply
    {
        var endpoint = await context.GetSendEndpoint(new Uri($"queue:{FulfillmentReplies.QueueName}"));
        await endpoint.Send(reply, send => send.CorrelationId = reply.OrderId, context.CancellationToken);
    }
}
