using System.Collections.Concurrent;
using Integration.EventBus.EventGrid;

namespace Integration.EventBus.Tests;

/// <summary>
/// Records enqueued notifications in memory instead of writing to a real EF Core outbox table, so
/// EventGridIntegrationEventBus can be unit-tested without a database — no mocking library is
/// used anywhere in this repo (see the other Domain.Tests projects), so this is a hand-written
/// fake rather than a Moq/NSubstitute setup.
/// </summary>
public sealed class FakeEventGridOutboxWriter : IEventGridOutboxWriter
{
    private readonly ConcurrentQueue<EventGridNotification> _enqueued = new();

    public IReadOnlyCollection<EventGridNotification> Enqueued => _enqueued.ToArray();

    public Task EnqueueAsync(EventGridNotification notification, CancellationToken cancellationToken = default)
    {
        _enqueued.Enqueue(notification);
        return Task.CompletedTask;
    }
}
