using System.Text.Json;
using Integration.EventBus.EventGrid;
using Integration.EventBus.Notifications;
using Microsoft.Extensions.Options;
using Workers.Notification.EventGrid;
using Workers.Notification.Notifications;

namespace Workers.Notification;

/// <summary>The loop's waits, behind a seam so tests can record them instead of sleeping.</summary>
public class LoopDelay
{
    public virtual Task WaitAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.Delay(delay, cancellationToken);
}

/// <summary>
/// Pulls OrderPlaced notifications from the Event Grid queue subscription and "sends" the customer
/// notification for each (docs/architecture.md section 12). Per received event:
/// <list type="bullet">
/// <item>already handled (same CloudEvent id): acknowledge, don't notify again;</item>
/// <item>unknown type or undeserializable data: reject and log the alertable
/// NotificationEventRejected (the poison path);</item>
/// <item>delivered more than MaxDeliveryAttempts times: reject and alert, instead of releasing
/// forever;</item>
/// <item>otherwise notify ("order-received", or "order-under-review" when the fraud check flagged
/// it), then acknowledge. A failure while notifying releases the event for another delivery.</item>
/// </list>
/// Receive failures back off exponentially (capped), so an unreachable Event Grid never causes a
/// hot loop. On shutdown, events received but not yet handled are released.
/// </summary>
public sealed class NotificationPullLoop(
    INotificationEventSource source,
    ICustomerNotifier notifier,
    IOptions<NotificationWorkerOptions> options,
    LoopDelay delay,
    ILogger<NotificationPullLoop> logger) : BackgroundService
{
    private readonly NotificationWorkerOptions _options = options.Value;
    private readonly RecentlyHandledEvents _handled = new(options.Value.RecentlyHandledCapacity);
    private readonly DeliveryAttempts _attempts = new(options.Value.RecentlyHandledCapacity);

    private enum Outcome
    {
        Acknowledge,
        Release,
        Reject,
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var consecutiveReceiveFailures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            IReadOnlyList<ReceivedEvent> batch;
            try
            {
                batch = await source.ReceiveAsync(stoppingToken);
                consecutiveReceiveFailures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveReceiveFailures++;
                var backoff = ReceiveBackoff(consecutiveReceiveFailures);
                logger.LogWarning(
                    NotificationLogEvents.ReceiveFailed,
                    ex,
                    "Receiving from Event Grid failed ({ConsecutiveFailures} in a row); retrying in {Backoff}.",
                    consecutiveReceiveFailures,
                    backoff);
                if (!await WaitAsync(backoff, stoppingToken))
                {
                    break;
                }

                continue;
            }

            var released = await ProcessBatchAsync(batch, stoppingToken);

            // The emulator hands a released event straight back (and Azure may, with no delay):
            // pause rather than spin on an event that just failed.
            if (released && !await WaitAsync(_options.PauseAfterRelease, stoppingToken))
            {
                break;
            }
        }
    }

    /// <summary>The wait after the <paramref name="failures"/>-th consecutive receive failure:
    /// Initial, 2x, 4x, ... capped at Max.</summary>
    public TimeSpan ReceiveBackoff(int failures)
    {
        var factor = Math.Pow(2, Math.Min(failures - 1, 30));
        var backoff = TimeSpan.FromMilliseconds(_options.ReceiveBackoffInitial.TotalMilliseconds * factor);
        return backoff < _options.ReceiveBackoffMax ? backoff : _options.ReceiveBackoffMax;
    }

    /// <returns>Whether anything was released.</returns>
    private async Task<bool> ProcessBatchAsync(IReadOnlyList<ReceivedEvent> batch, CancellationToken stoppingToken)
    {
        var anyReleased = false;
        var unhandled = new List<ReceivedEvent>();

        foreach (var received in batch)
        {
            if (stoppingToken.IsCancellationRequested)
            {
                unhandled.Add(received);
                continue;
            }

            var orderId = OrderIdFromSubject(received.Event.Subject);
            using var span = NotificationTrace.StartProcessActivity(received.Event, orderId);
            using var scope = logger.BeginScope(new Dictionary<string, object?>
            {
                ["CloudEventId"] = received.Event.Id,
                ["OrderId"] = orderId,
            });

            Outcome outcome;
            try
            {
                outcome = await HandleAsync(received, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Shutdown interrupted the notification itself: give the event back.
                unhandled.Add(received);
                continue;
            }

            await SettleAsync(outcome, received);
            anyReleased |= outcome == Outcome.Release;
        }

        if (unhandled.Count > 0)
        {
            await ReleaseOnShutdownAsync(unhandled);
        }

        return anyReleased;
    }

    private async Task<Outcome> HandleAsync(ReceivedEvent received, CancellationToken stoppingToken)
    {
        var cloudEvent = received.Event;

        if (_handled.Contains(cloudEvent.Id))
        {
            logger.LogInformation(
                NotificationLogEvents.DuplicateEventSkipped,
                "Event {CloudEventId} was already handled; acknowledging the duplicate without notifying again.",
                cloudEvent.Id);
            return Outcome.Acknowledge;
        }

        if (cloudEvent.Type != OrderPlacedNotificationV1.CloudEventType)
        {
            return Reject(cloudEvent.Id, $"Unknown event type '{cloudEvent.Type}'.");
        }

        OrderPlacedNotificationV1? notification;
        try
        {
            notification = cloudEvent.Data is null
                ? null
                : cloudEvent.Data.ToObjectFromJson<OrderPlacedNotificationV1>(EventGridNotifications.SerializerOptions);
        }
        catch (JsonException ex)
        {
            return Reject(cloudEvent.Id, $"Data does not deserialize as {nameof(OrderPlacedNotificationV1)}: {ex.Message}");
        }

        if (notification is null || notification.OrderId == Guid.Empty || string.IsNullOrWhiteSpace(notification.CustomerId))
        {
            return Reject(cloudEvent.Id, $"Data is missing or incomplete for {nameof(OrderPlacedNotificationV1)}.");
        }

        var attempts = Math.Max(received.DeliveryCount, _attempts.Record(cloudEvent.Id));
        if (attempts > _options.MaxDeliveryAttempts)
        {
            return Reject(cloudEvent.Id, $"Delivered {attempts} times, more than the maximum of {_options.MaxDeliveryAttempts}.");
        }

        try
        {
            await notifier.NotifyAsync(notification, NotificationTemplates.For(notification), stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(
                NotificationLogEvents.NotificationDeferred,
                ex,
                "Notifying about order {OrderId} failed on attempt {Attempt} of {MaxDeliveryAttempts}; releasing event {CloudEventId} for redelivery.",
                notification.OrderId,
                attempts,
                _options.MaxDeliveryAttempts,
                cloudEvent.Id);
            return Outcome.Release;
        }

        // Remembered before the acknowledge: if that fails and the event comes back, it's a
        // duplicate, not a second notification.
        _handled.Add(cloudEvent.Id);
        return Outcome.Acknowledge;
    }

    private Outcome Reject(string cloudEventId, string reason)
    {
        logger.LogError(
            NotificationLogEvents.NotificationEventRejected,
            "NotificationEventRejected: event {CloudEventId} rejected and will not be redelivered. {Reason} " +
            "(The emulator drops it; in Azure the subscription would dead-letter it to its storage container.)",
            cloudEventId,
            reason);
        return Outcome.Reject;
    }

    private async Task SettleAsync(Outcome outcome, ReceivedEvent received)
    {
        // Settling must not be skipped because shutdown started mid-handling: a lock left behind
        // is stranded in the emulator (no lock expiry). Bounded by SettleTimeout instead.
        using var timeout = new CancellationTokenSource(_options.SettleTimeout);
        IReadOnlyList<string> tokens = [received.LockToken];
        try
        {
            var settle = outcome switch
            {
                Outcome.Acknowledge => source.AcknowledgeAsync(tokens, timeout.Token),
                Outcome.Release => source.ReleaseAsync(tokens, timeout.Token),
                _ => source.RejectAsync(tokens, timeout.Token),
            };
            await settle;
        }
        catch (Exception ex)
        {
            // The event stays locked; Azure redelivers it once the lock expires, and the dedupe set
            // or the delivery limit handles it then.
            logger.LogWarning(
                NotificationLogEvents.SettleFailed,
                ex,
                "Could not {Outcome} event {CloudEventId}; it will be redelivered after its lock expires.",
                outcome,
                received.Event.Id);
        }
    }

    private async Task ReleaseOnShutdownAsync(IReadOnlyList<ReceivedEvent> unhandled)
    {
        using var timeout = new CancellationTokenSource(_options.SettleTimeout);
        try
        {
            await source.ReleaseAsync(unhandled.Select(e => e.LockToken).ToList(), timeout.Token);
            logger.LogInformation(
                NotificationLogEvents.ReleasedOnShutdown,
                "Shutting down: released {Count} received but unhandled event(s): {CloudEventIds}.",
                unhandled.Count,
                unhandled.Select(e => e.Event.Id).ToList());
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                NotificationLogEvents.SettleFailed,
                ex,
                "Shutting down: could not release {Count} unhandled event(s): {CloudEventIds}.",
                unhandled.Count,
                unhandled.Select(e => e.Event.Id).ToList());
        }
    }

    /// <returns>False if shutdown interrupted the wait.</returns>
    private async Task<bool> WaitAsync(TimeSpan duration, CancellationToken stoppingToken)
    {
        try
        {
            await delay.WaitAsync(duration, stoppingToken);
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>"orders/{OrderId}" (the publisher's subject), so even an event whose data can't be
    /// read is logged with its OrderId.</summary>
    private static Guid? OrderIdFromSubject(string? subject) =>
        subject is not null && subject.StartsWith("orders/", StringComparison.Ordinal) && Guid.TryParse(subject["orders/".Length..], out var orderId)
            ? orderId
            : null;
}
