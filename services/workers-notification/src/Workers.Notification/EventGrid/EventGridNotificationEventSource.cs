using Azure.Messaging.EventGrid.Namespaces;
using Microsoft.Extensions.Options;

namespace Workers.Notification.EventGrid;

/// <summary>
/// <see cref="INotificationEventSource"/> over the GA EventGridReceiverClient. A settle call that
/// lists a token as failed (an expired or unknown lock) throws, so the loop logs it: the event
/// then comes back after its lock expires (Azure) and the dedupe set or the delivery limit deals
/// with it.
/// </summary>
public sealed class EventGridNotificationEventSource(
    EventGridReceiverClient client,
    IOptions<NotificationWorkerOptions> options) : INotificationEventSource
{
    private readonly NotificationWorkerOptions _options = options.Value;

    public async Task<IReadOnlyList<ReceivedEvent>> ReceiveAsync(CancellationToken cancellationToken)
    {
        ReceiveResult result = await client.ReceiveAsync(_options.MaxEvents, _options.MaxWaitTime, cancellationToken);
        return result.Details
            .Select(detail => new ReceivedEvent(detail.Event, detail.BrokerProperties.LockToken, detail.BrokerProperties.DeliveryCount))
            .ToList();
    }

    public async Task AcknowledgeAsync(IReadOnlyList<string> lockTokens, CancellationToken cancellationToken)
    {
        AcknowledgeResult result = await client.AcknowledgeAsync(lockTokens, cancellationToken);
        ThrowIfAnyFailed("acknowledge", result.FailedLockTokens);
    }

    public async Task ReleaseAsync(IReadOnlyList<string> lockTokens, CancellationToken cancellationToken)
    {
        ReleaseResult result = await client.ReleaseAsync(lockTokens, ReleaseDelay(), cancellationToken);
        ThrowIfAnyFailed("release", result.FailedLockTokens);
    }

    public async Task RejectAsync(IReadOnlyList<string> lockTokens, CancellationToken cancellationToken)
    {
        RejectResult result = await client.RejectAsync(lockTokens, cancellationToken);
        ThrowIfAnyFailed("reject", result.FailedLockTokens);
    }

    private ReleaseDelay ReleaseDelay() => _options.ReleaseDelaySeconds switch
    {
        0 => Azure.Messaging.EventGrid.Namespaces.ReleaseDelay.NoDelay,
        10 => Azure.Messaging.EventGrid.Namespaces.ReleaseDelay.TenSeconds,
        60 => Azure.Messaging.EventGrid.Namespaces.ReleaseDelay.OneMinute,
        600 => Azure.Messaging.EventGrid.Namespaces.ReleaseDelay.TenMinutes,
        3600 => Azure.Messaging.EventGrid.Namespaces.ReleaseDelay.OneHour,
        var other => throw new InvalidOperationException(
            $"Notifications:ReleaseDelaySeconds must be 0, 10, 60, 600 or 3600 (Event Grid's allowed values), not {other}."),
    };

    private static void ThrowIfAnyFailed(string operation, IReadOnlyList<FailedLockToken> failed)
    {
        if (failed.Count > 0)
        {
            throw new InvalidOperationException(
                $"Event Grid could not {operation} {failed.Count} lock token(s): {string.Join("; ", failed.Select(f => f.Error?.Message))}");
        }
    }
}
