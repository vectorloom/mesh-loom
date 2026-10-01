using System.Collections.Concurrent;
using Azure.Messaging;
using Integration.EventBus.EventGrid;
using Integration.EventBus.Notifications;
using Workers.Notification;
using Workers.Notification.EventGrid;
using Workers.Notification.Notifications;

namespace Workers.Notification.Tests;

/// <summary>
/// A scripted queue subscription. Receives hand out scripted batches (or throw scripted
/// exceptions) in order; once the script runs out, a receive blocks until it's cancelled, like a
/// long poll on an empty subscription. A release puts the event back at the end of the queue,
/// the way the emulator does, with its delivery count bumped only when
/// <see cref="BrokerCountsDeliveries"/> is set (Azure) and left at 1 otherwise (the emulator).
/// Every settlement is recorded by lock token, and the event behind it can be looked up.
/// </summary>
public sealed class FakeEventSource : INotificationEventSource
{
    private readonly ConcurrentQueue<object> _script = new();
    private readonly ConcurrentDictionary<string, ReceivedEvent> _byLockToken = new();
    private readonly SemaphoreSlim _available = new(0);
    private int _lockTokens;
    private int _receiveCalls;

    public bool BrokerCountsDeliveries { get; init; }

    public ConcurrentQueue<string> Acknowledged { get; } = new();

    public ConcurrentQueue<string> Released { get; } = new();

    public ConcurrentQueue<string> Rejected { get; } = new();

    public int ReceiveCalls => Volatile.Read(ref _receiveCalls);

    /// <summary>The CloudEvent ids settled each way (lock tokens are per delivery).</summary>
    public IReadOnlyList<string> AcknowledgedIds => Acknowledged.Select(IdOf).ToList();

    public IReadOnlyList<string> ReleasedIds => Released.Select(IdOf).ToList();

    public IReadOnlyList<string> RejectedIds => Rejected.Select(IdOf).ToList();

    /// <summary>Queues one receive that returns these events, each a fresh delivery.</summary>
    public void Enqueue(params CloudEvent[] events) => Enqueue(events.Select(e => (e, 1)).ToArray());

    public void Enqueue(params (CloudEvent Event, int DeliveryCount)[] events)
    {
        _script.Enqueue(events.Select(e => Deliver(e.Event, e.DeliveryCount)).ToList());
        _available.Release();
    }

    /// <summary>Queues one receive that throws.</summary>
    public void EnqueueFailure(Exception exception)
    {
        _script.Enqueue(exception);
        _available.Release();
    }

    public async Task<IReadOnlyList<ReceivedEvent>> ReceiveAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _receiveCalls);
        await _available.WaitAsync(cancellationToken);
        _script.TryDequeue(out var next);
        return next switch
        {
            Exception exception => throw exception,
            IReadOnlyList<ReceivedEvent> batch => batch,
            _ => [],
        };
    }

    public Task AcknowledgeAsync(IReadOnlyList<string> lockTokens, CancellationToken cancellationToken)
    {
        foreach (var token in lockTokens)
        {
            Acknowledged.Enqueue(token);
        }

        return Task.CompletedTask;
    }

    public Task ReleaseAsync(IReadOnlyList<string> lockTokens, CancellationToken cancellationToken)
    {
        foreach (var token in lockTokens)
        {
            Released.Enqueue(token);
            var released = _byLockToken[token];
            Enqueue((released.Event, BrokerCountsDeliveries ? released.DeliveryCount + 1 : 1));
        }

        return Task.CompletedTask;
    }

    public Task RejectAsync(IReadOnlyList<string> lockTokens, CancellationToken cancellationToken)
    {
        foreach (var token in lockTokens)
        {
            Rejected.Enqueue(token);
        }

        return Task.CompletedTask;
    }

    private ReceivedEvent Deliver(CloudEvent cloudEvent, int deliveryCount)
    {
        var delivery = new ReceivedEvent(cloudEvent, $"token-{Interlocked.Increment(ref _lockTokens)}", deliveryCount);
        _byLockToken[delivery.LockToken] = delivery;
        return delivery;
    }

    private string IdOf(string lockToken) => _byLockToken[lockToken].Event.Id;
}

/// <summary>Records every notification and lets a test decide, per call, whether it succeeds,
/// throws, or hangs until cancelled.</summary>
public sealed class ScriptedNotifier : ICustomerNotifier
{
    private readonly ConcurrentQueue<(OrderPlacedNotificationV1 Notification, string Template)> _calls = new();

    /// <summary>Called with the 1-based call number. Default: succeed.</summary>
    public Func<int, CancellationToken, Task> Behavior { get; set; } = (_, _) => Task.CompletedTask;

    public IReadOnlyList<(OrderPlacedNotificationV1 Notification, string Template)> Calls => _calls.ToList();

    public Task NotifyAsync(OrderPlacedNotificationV1 notification, string template, CancellationToken cancellationToken)
    {
        _calls.Enqueue((notification, template));
        return Behavior(_calls.Count, cancellationToken);
    }
}

/// <summary>Records the loop's waits instead of sleeping through them (a short real yield keeps a
/// failing loop from starving the test).</summary>
public sealed class RecordingDelay : LoopDelay
{
    private readonly ConcurrentQueue<TimeSpan> _waits = new();

    public IReadOnlyList<TimeSpan> Waits => _waits.ToList();

    public override async Task WaitAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        _waits.Enqueue(delay);
        await Task.Delay(TimeSpan.FromMilliseconds(5), cancellationToken);
    }
}

public static class TestEvents
{
    /// <summary>An OrderPlaced notification CloudEvent exactly as Orders.Api publishes it.</summary>
    public static CloudEvent OrderPlaced(bool requiresReview = false, Guid? orderId = null, string? id = null)
    {
        var order = orderId ?? Guid.NewGuid();
        var notification = new OrderPlacedNotificationV1(order, "customer-1", requiresReview ? 1500m : 42m, 2, requiresReview, DateTimeOffset.UtcNow);
        return new CloudEvent(
            "/services/orders-api",
            OrderPlacedNotificationV1.CloudEventType,
            BinaryData.FromObjectAsJson(notification, EventGridNotifications.SerializerOptions),
            "application/json",
            CloudEventDataFormat.Json)
        {
            Id = id ?? Guid.NewGuid().ToString(),
            Subject = $"orders/{order}",
        };
    }

    public static CloudEvent WithRawData(string type, string json, Guid? orderId = null) =>
        new("/services/orders-api", type, BinaryData.FromString(json), "application/json", CloudEventDataFormat.Json)
        {
            Id = Guid.NewGuid().ToString(),
            Subject = $"orders/{orderId ?? Guid.NewGuid()}",
        };
}
