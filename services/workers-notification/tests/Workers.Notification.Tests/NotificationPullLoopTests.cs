using System.Diagnostics;
using MeshLoom.Testing;
using MeshLoom.Testing.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Workers.Notification.Notifications;

namespace Workers.Notification.Tests;

/// <summary>
/// The pull loop's rules (docs/architecture.md section 12), driven through a scripted event source
/// so every branch runs without a broker. The real loop runs as a hosted service, started and
/// stopped the way the host does it.
/// </summary>
public sealed class NotificationPullLoopTests : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly CapturingLoggerProvider _logs = new();
    private readonly ScriptedNotifier _notifier = new();
    private readonly RecordingDelay _delay = new();
    private readonly NotificationWorkerOptions _options = new()
    {
        MaxDeliveryAttempts = 3,
        PauseAfterRelease = TimeSpan.FromSeconds(5),
        ReceiveBackoffInitial = TimeSpan.FromSeconds(1),
        ReceiveBackoffMax = TimeSpan.FromSeconds(8),
        SettleTimeout = TimeSpan.FromSeconds(2),
    };

    private ILoggerFactory? _loggerFactory;
    private NotificationPullLoop? _loop;

    private FakeEventSource Source { get; set; } = new();

    [Fact]
    public async Task ValidEvent_IsNotifiedWithOrderReceived_ThenAcknowledged()
    {
        var cloudEvent = TestEvents.OrderPlaced();
        Source.Enqueue(cloudEvent);

        await StartAsync();
        await WaitUntilAsync(() => Source.Acknowledged.Count == 1);

        var (notification, template) = Assert.Single(_notifier.Calls);
        Assert.Equal(NotificationTemplates.OrderReceived, template);
        Assert.Equal([cloudEvent.Id], Source.AcknowledgedIds);
        Assert.Empty(Source.Released);
        Assert.Empty(Source.Rejected);

        var notified = Assert.Single(_logs.Entries, e => e.EventId == NotificationLogEvents.CustomerNotified);
        Assert.Contains(notification.OrderId.ToString(), notified.Message);
        Assert.Contains("order-received", notified.Message);
    }

    [Fact]
    public async Task FlaggedOrder_IsNotifiedWithOrderUnderReview()
    {
        Source.Enqueue(TestEvents.OrderPlaced(requiresReview: true));

        await StartAsync();
        await WaitUntilAsync(() => Source.Acknowledged.Count == 1);

        Assert.Equal(NotificationTemplates.OrderUnderReview, Assert.Single(_notifier.Calls).Template);
        Assert.Contains("order-under-review", Assert.Single(_logs.Entries, e => e.EventId == NotificationLogEvents.CustomerNotified).Message);
    }

    [Theory]
    [InlineData("MeshLoom.Orders.SomethingElse.v1", """{"orderId":"5f1c1e8e-1d1a-4b6e-9c51-6f0f6f0f6f0f","customerId":"c"}""")] // unknown type
    [InlineData("MeshLoom.Orders.OrderPlaced.v1", "this is not json")] // undeserializable
    [InlineData("MeshLoom.Orders.OrderPlaced.v1", """{"totalAmount":5}""")] // no OrderId/CustomerId
    [InlineData("MeshLoom.Orders.OrderPlaced.v1", "null")]
    public async Task MalformedEvent_IsRejectedWithAnAlert_NeverAcknowledgedOrNotified(string type, string json)
    {
        var orderId = Guid.NewGuid();
        var cloudEvent = TestEvents.WithRawData(type, json, orderId);
        Source.Enqueue(cloudEvent);

        await StartAsync();
        await WaitUntilAsync(() => Source.Rejected.Count == 1);

        Assert.Equal([cloudEvent.Id], Source.RejectedIds);
        Assert.Empty(Source.Acknowledged);
        Assert.Empty(Source.Released);
        Assert.Empty(_notifier.Calls);

        var alert = Assert.Single(_logs.Entries, e => e.EventId == NotificationLogEvents.NotificationEventRejected);
        Assert.Equal(LogLevel.Error, alert.Level);
        Assert.Contains(cloudEvent.Id, alert.Message);

        // Scoped with the CloudEvent id and, from the subject, the OrderId, even though the data
        // couldn't be read.
        Assert.Equal(cloudEvent.Id, alert.ScopeValue("CloudEventId"));
        Assert.Equal(orderId, alert.ScopeValue("OrderId"));
    }

    [Fact]
    public async Task TransientFailure_ReleasesTheEvent_AndTheRedeliveryIsHandled()
    {
        _notifier.Behavior = (call, _) => call == 1 ? throw new HttpRequestException("mail provider unavailable") : Task.CompletedTask;
        var cloudEvent = TestEvents.OrderPlaced();
        Source.Enqueue(cloudEvent);

        await StartAsync();
        await WaitUntilAsync(() => Source.Acknowledged.Count == 1);

        Assert.Equal([cloudEvent.Id], Source.ReleasedIds);
        Assert.Equal([cloudEvent.Id], Source.AcknowledgedIds);
        Assert.Empty(Source.Rejected);
        Assert.Equal(2, _notifier.Calls.Count);
        Assert.Single(_logs.Entries, e => e.EventId == NotificationLogEvents.NotificationDeferred);

        // After a release the loop pauses instead of pulling the event straight back.
        Assert.Contains(_options.PauseAfterRelease, _delay.Waits);
    }

    [Fact]
    public async Task PersistentFailure_WithTheEmulatorsConstantDeliveryCount_IsRejectedAfterMaxAttempts()
    {
        // The emulator reports deliveryCount 1 on every redelivery, so only the worker's own count
        // per CloudEvent id can stop the loop.
        _notifier.Behavior = (_, _) => throw new HttpRequestException("mail provider unavailable");
        var cloudEvent = TestEvents.OrderPlaced();
        Source.Enqueue(cloudEvent);

        await StartAsync();
        await WaitUntilAsync(() => Source.Rejected.Count == 1);

        Assert.Equal(_options.MaxDeliveryAttempts, _notifier.Calls.Count);
        Assert.Equal(_options.MaxDeliveryAttempts, Source.Released.Count);
        Assert.Equal([cloudEvent.Id], Source.RejectedIds);
        Assert.Empty(Source.Acknowledged);
        var alert = Assert.Single(_logs.Entries, e => e.EventId == NotificationLogEvents.NotificationEventRejected);
        Assert.Contains("more than the maximum of 3", alert.Message);
    }

    [Fact]
    public async Task BrokerDeliveryCountOverMax_IsRejectedWithoutAnotherAttempt()
    {
        // Azure's deliveryCount: this event has already been delivered more often than allowed.
        var cloudEvent = TestEvents.OrderPlaced();
        Source.Enqueue((cloudEvent, _options.MaxDeliveryAttempts + 1));

        await StartAsync();
        await WaitUntilAsync(() => Source.Rejected.Count == 1);

        Assert.Empty(_notifier.Calls);
        Assert.Empty(Source.Acknowledged);
        Assert.Single(_logs.Entries, e => e.EventId == NotificationLogEvents.NotificationEventRejected);
    }

    [Fact]
    public async Task DuplicateCloudEventId_IsNotifiedOnce_AndBothDeliveriesAreAcknowledged()
    {
        var cloudEvent = TestEvents.OrderPlaced();
        Source.Enqueue(cloudEvent);
        Source.Enqueue(cloudEvent); // e.g. the acknowledge was lost and Event Grid redelivered

        await StartAsync();
        await WaitUntilAsync(() => Source.Acknowledged.Count == 2);

        Assert.Single(_notifier.Calls);
        Assert.Equal([cloudEvent.Id, cloudEvent.Id], Source.AcknowledgedIds);
        Assert.Single(_logs.Entries, e => e.EventId == NotificationLogEvents.DuplicateEventSkipped);
    }

    [Fact]
    public async Task Shutdown_ReleasesEventsReceivedButNotHandled()
    {
        // The first notification hangs until shutdown cancels it; the second event in the batch
        // is never reached.
        var started = new TaskCompletionSource();
        _notifier.Behavior = async (_, cancellationToken) =>
        {
            started.TrySetResult();
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken);
        };
        var first = TestEvents.OrderPlaced();
        var second = TestEvents.OrderPlaced();
        Source.Enqueue(first, second);

        await StartAsync();
        await started.Task.WaitAsync(Timeout);
        await _loop!.StopAsync(CancellationToken.None);

        Assert.Equal([first.Id, second.Id], Source.ReleasedIds);
        Assert.Empty(Source.Acknowledged);
        Assert.Empty(Source.Rejected);
        Assert.Single(_logs.Entries, e => e.EventId == NotificationLogEvents.ReleasedOnShutdown);
    }

    [Fact]
    public async Task Shutdown_WhileWaitingOnAnEmptyReceive_StopsPromptly()
    {
        await StartAsync();
        await WaitUntilAsync(() => Source.ReceiveCalls == 1);

        await _loop!.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Empty(Source.Released);
    }

    [Fact]
    public async Task ReceiveFailures_BackOffExponentially_UpToTheCap_AndResetAfterASuccess()
    {
        for (var i = 0; i < 6; i++)
        {
            Source.EnqueueFailure(new HttpRequestException("Event Grid unreachable"));
        }

        var cloudEvent = TestEvents.OrderPlaced();
        Source.Enqueue(cloudEvent);
        Source.EnqueueFailure(new HttpRequestException("Event Grid unreachable again"));

        await StartAsync();
        await WaitUntilAsync(() => _delay.Waits.Count == 7);

        // 1 s, 2 s, 4 s, then capped at 8 s; after the successful receive it starts over at 1 s.
        Assert.Equal(
            new[] { 1, 2, 4, 8, 8, 8, 1 }.Select(s => TimeSpan.FromSeconds(s)),
            _delay.Waits);
        Assert.Equal([cloudEvent.Id], Source.AcknowledgedIds);
        Assert.Equal(7, _logs.Entries.Count(e => e.EventId == NotificationLogEvents.ReceiveFailed));
    }

    [Fact]
    public async Task EveryLogLine_ForAnEvent_CarriesItsCloudEventIdAndOrderId()
    {
        _notifier.Behavior = (call, _) => call == 1 ? throw new HttpRequestException("transient") : Task.CompletedTask;
        var orderId = Guid.NewGuid();
        var cloudEvent = TestEvents.OrderPlaced(orderId: orderId);
        Source.Enqueue(cloudEvent);

        await StartAsync();
        await WaitUntilAsync(() => Source.Acknowledged.Count == 1);

        var eventLines = _logs.Entries.Where(e => e.Category.StartsWith("Workers.Notification", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, eventLines.Count); // NotificationDeferred, then CustomerNotified
        Assert.All(eventLines, line =>
        {
            Assert.Equal(cloudEvent.Id, line.ScopeValue("CloudEventId"));
            Assert.Equal(orderId, line.ScopeValue("OrderId"));
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_loop is not null)
        {
            await _loop.StopAsync(CancellationToken.None);
            _loop.Dispose();
        }

        _loggerFactory?.Dispose();
    }

    /// <summary>Milestone 6: the event's CloudEvents traceparent (set by Orders.Api's outbox
    /// dispatcher to its publish span) is the parent of the handling span, so the notification is
    /// part of the order's trace; the span carries the order's id.</summary>
    [Fact]
    public async Task AnEventsTraceparent_IsContinued_WhileItIsHandled()
    {
        using var listening = new ActivityCapture("MeshLoom");
        var publishTrace = ActivityTraceId.CreateRandom();
        var publishSpan = ActivitySpanId.CreateRandom();
        var orderId = Guid.NewGuid();
        var cloudEvent = TestEvents.OrderPlaced(orderId: orderId);
        cloudEvent.ExtensionAttributes["traceparent"] = $"00-{publishTrace}-{publishSpan}-01";
        ActivityTraceId? notifiedIn = null;
        _notifier.Behavior = (_, _) =>
        {
            notifiedIn = Activity.Current?.TraceId;
            return Task.CompletedTask;
        };
        Source.Enqueue(cloudEvent);

        await StartAsync();
        await WaitUntilAsync(() => Source.Acknowledged.Count == 1);

        Assert.Equal(publishTrace, notifiedIn);
        var handled = Assert.Single(listening.Stopped, span => span.Kind == ActivityKind.Consumer);
        Assert.Equal(publishSpan, handled.ParentSpanId);
        Assert.Equal(orderId.ToString(), handled.GetTagItem("order.id"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-traceparent")]
    public async Task AnEventWithoutUsableTraceContext_IsStillHandled_InATraceOfItsOwn(string? traceParent)
    {
        using var listening = new ActivityCapture("MeshLoom");
        var cloudEvent = TestEvents.OrderPlaced();
        if (traceParent is not null)
        {
            cloudEvent.ExtensionAttributes["traceparent"] = traceParent;
        }

        Source.Enqueue(cloudEvent);

        await StartAsync();
        await WaitUntilAsync(() => Source.Acknowledged.Count == 1);

        Assert.Single(_notifier.Calls);
        var handled = Assert.Single(listening.Stopped, span => span.Kind == ActivityKind.Consumer);
        Assert.Equal(default, handled.ParentSpanId);
    }

    private async Task StartAsync()
    {
        _loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(_logs).SetMinimumLevel(LogLevel.Debug));
        _loop = new NotificationPullLoop(
            Source,
            new ScriptedLoggingNotifier(_notifier, _loggerFactory.CreateLogger<LoggingCustomerNotifier>()),
            Options.Create(_options),
            _delay,
            _loggerFactory.CreateLogger<NotificationPullLoop>());
        await _loop.StartAsync(CancellationToken.None);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the pull loop.");
            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }
    }

    /// <summary>The scripted behavior first; on success, the real notifier, so the
    /// CustomerNotified log entry the tests assert on is the production one.</summary>
    private sealed class ScriptedLoggingNotifier(ScriptedNotifier scripted, ILogger<LoggingCustomerNotifier> logger) : ICustomerNotifier
    {
        private readonly LoggingCustomerNotifier _real = new(logger);

        public async Task NotifyAsync(Integration.EventBus.Notifications.OrderPlacedNotificationV1 notification, string template, CancellationToken cancellationToken)
        {
            await scripted.NotifyAsync(notification, template, cancellationToken);
            await _real.NotifyAsync(notification, template, cancellationToken);
        }
    }
}
