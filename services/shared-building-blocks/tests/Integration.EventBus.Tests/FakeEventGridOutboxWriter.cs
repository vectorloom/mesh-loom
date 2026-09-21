using System.Collections.Concurrent;
using Integration.EventBus.EventGrid;

namespace Integration.EventBus.Tests;

/// <summary>
/// Records enqueued events in memory instead of writing to a real EF Core outbox table, so
/// EventGridIntegrationEventBus can be unit-tested without a database — no mocking library is
/// used anywhere in this repo (see the other Domain.Tests projects), so this is a hand-written
/// fake rather than a Moq/NSubstitute setup.
/// </summary>
public sealed class FakeEventGridOutboxWriter : IEventGridOutboxWriter
{
    private readonly ConcurrentQueue<IIntegrationEvent> _enqueued = new();

    public IReadOnlyCollection<IIntegrationEvent> Enqueued => _enqueued.ToArray();

    public Task EnqueueAsync(IIntegrationEvent @event, CancellationToken cancellationToken = default)
    {
        _enqueued.Enqueue(@event);
        return Task.CompletedTask;
    }
}
