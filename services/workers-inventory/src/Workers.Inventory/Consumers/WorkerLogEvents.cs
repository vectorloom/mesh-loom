namespace Workers.Inventory.Consumers;

/// <summary>Stable EventIds, so alerts and Seq queries can match on the name.</summary>
public static class WorkerLogEvents
{
    /// <summary>
    /// A message left this worker for the queue's native dead-letter queue. The alertable event
    /// docs/coding-standards.md ("Dead-letter awareness") requires.
    /// </summary>
    public static readonly EventId MessageDeadLettered = new(4001, nameof(MessageDeadLettered));

    public static readonly EventId OrderSkippedPendingReview = new(4002, nameof(OrderSkippedPendingReview));

    public static readonly EventId StepAlreadyDone = new(4003, nameof(StepAlreadyDone));
}
