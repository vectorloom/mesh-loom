namespace Integration.EventBus.Replies;

/// <summary>
/// A worker's answer to one Order Fulfillment saga command (Milestone 4), sent to the single named
/// queue "fulfillment-replies" with CorrelationId = OrderId. The saga's relay function raises it as
/// an external event on the orchestration whose instance id is <see cref="OrderId"/>.
/// <para>
/// A business outcome (stock short, card declined, carrier rejected) is a reply, never an
/// exception: only technical failures go through the workers' retries, delayed redelivery and the
/// dead-letter queue. Same additive-only versioning rule as events and commands.
/// </para>
/// </summary>
public interface IFulfillmentReply
{
    Guid OrderId { get; }

    /// <summary>The CommandId of the command this answers.</summary>
    Guid CommandId { get; }
}

public static class FulfillmentReplies
{
    public const string QueueName = "fulfillment-replies";
}
