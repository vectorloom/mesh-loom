using Azure.Messaging;

namespace Workers.Notification.EventGrid;

/// <summary>One received event: the CloudEvent, the lock token that settles it, and the broker's
/// delivery count (always 1 in the emulator, see docs/architecture.md section 2b).</summary>
public sealed record ReceivedEvent(CloudEvent Event, string LockToken, int DeliveryCount);

/// <summary>
/// The thin seam between the pull loop and Event Grid's queue subscription: receive, then settle
/// each lock token one of three ways. <see cref="EventGridNotificationEventSource"/> is the only
/// production implementation; the unit tests script a fake, so every branch of the loop runs
/// without a broker.
/// </summary>
public interface INotificationEventSource
{
    Task<IReadOnlyList<ReceivedEvent>> ReceiveAsync(CancellationToken cancellationToken);

    /// <summary>Handled: delete it.</summary>
    Task AcknowledgeAsync(IReadOnlyList<string> lockTokens, CancellationToken cancellationToken);

    /// <summary>Not handled this time: make it available again (after the configured delay, in
    /// Azure).</summary>
    Task ReleaseAsync(IReadOnlyList<string> lockTokens, CancellationToken cancellationToken);

    /// <summary>Never going to be handled: dead-letter it (Azure, if the subscription has a
    /// dead-letter destination) or drop it.</summary>
    Task RejectAsync(IReadOnlyList<string> lockTokens, CancellationToken cancellationToken);
}
