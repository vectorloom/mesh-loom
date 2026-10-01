using Microsoft.Extensions.Logging;

namespace BuildingBlocks.Messaging.Workers;

/// <summary>Stable EventIds shared by every worker, so alerts and Seq queries can match on the
/// name. Worker-specific events start at 4100 (Workers.Inventory's predate this and keep 4002).</summary>
public static class MessagingLogEvents
{
    /// <summary>
    /// A message left a worker for its queue's native dead-letter queue. The alertable event
    /// docs/coding-standards.md ("Dead-letter awareness") requires.
    /// </summary>
    public static readonly EventId MessageDeadLettered = new(4001, nameof(MessageDeadLettered));

    /// <summary>A status update answered 422: a later step already moved the order on, so the
    /// delivery is acknowledged without retrying or sending anything.</summary>
    public static readonly EventId StepAlreadyDone = new(4003, nameof(StepAlreadyDone));
}
