using BuildingBlocks.Messaging.Workers;

namespace Workers.Inventory.Consumers;

/// <summary>Stable EventIds, so alerts and Seq queries can match on the name.</summary>
public static class WorkerLogEvents
{
    /// <summary>Shared by every worker (<see cref="MessagingLogEvents.MessageDeadLettered"/>).</summary>
    public static readonly EventId MessageDeadLettered = MessagingLogEvents.MessageDeadLettered;

    public static readonly EventId OrderSkippedPendingReview = new(4002, nameof(OrderSkippedPendingReview));

    /// <summary>Shared by every worker (<see cref="MessagingLogEvents.StepAlreadyDone"/>).</summary>
    public static readonly EventId StepAlreadyDone = MessagingLogEvents.StepAlreadyDone;
}
