namespace Workers.Notification;

/// <summary>Workers.Notification's EventIds (worker-specific range, from 4100; see
/// BuildingBlocks.Messaging.Workers.MessagingLogEvents), so Seq queries and alerts can match on
/// the name.</summary>
public static class NotificationLogEvents
{
    public static readonly EventId CustomerNotified = new(4100, nameof(CustomerNotified));

    /// <summary>
    /// Alertable: an event was rejected, so it will never be handled. Its type is unknown, its data
    /// doesn't deserialize, or it ran out of delivery attempts. The emulator has no dead-letter
    /// destination, so this log entry is the only trace of it. In Azure the subscription would
    /// dead-letter rejected events to a storage blob container, where they could be inspected and
    /// replayed.
    /// </summary>
    public static readonly EventId NotificationEventRejected = new(4101, nameof(NotificationEventRejected));

    /// <summary>Handling failed transiently; the event was released for another attempt.</summary>
    public static readonly EventId NotificationDeferred = new(4102, nameof(NotificationDeferred));

    public static readonly EventId DuplicateEventSkipped = new(4103, nameof(DuplicateEventSkipped));

    public static readonly EventId ReceiveFailed = new(4104, nameof(ReceiveFailed));

    public static readonly EventId SettleFailed = new(4105, nameof(SettleFailed));

    public static readonly EventId ReleasedOnShutdown = new(4106, nameof(ReleasedOnShutdown));
}
