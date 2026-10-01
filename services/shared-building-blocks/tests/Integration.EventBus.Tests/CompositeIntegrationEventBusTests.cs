using Integration.EventBus.EventGrid;
using Integration.EventBus.Notifications;
using Integration.EventBus.Events;
using Integration.EventBus.ServiceBus;
using MassTransit;
using MassTransit.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Integration.EventBus.Tests;

/// <summary>
/// Exercises CompositeIntegrationEventBus end to end against MassTransit's built-in in-memory
/// test harness (no real broker — appropriate for a unit test per docs/coding-standards.md) to
/// prove PublishAsync really does fan out to both legs, not just that the classes compile
/// against each other's interfaces.
/// </summary>
public class CompositeIntegrationEventBusTests : IAsyncLifetime
{
    private ServiceProvider _provider = null!;
    private ITestHarness _harness = null!;
    private FakeEventGridOutboxWriter _eventGridWriter = null!;

    public async Task InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddMassTransitTestHarness();
        services.AddIntegrationEventBus();
        services.AddSingleton<FakeEventGridOutboxWriter>();
        services.AddSingleton<IEventGridOutboxWriter>(sp => sp.GetRequiredService<FakeEventGridOutboxWriter>());

        _provider = services.BuildServiceProvider(validateScopes: true);
        _harness = _provider.GetRequiredService<ITestHarness>();
        _eventGridWriter = _provider.GetRequiredService<FakeEventGridOutboxWriter>();

        await _harness.Start();
    }

    public async Task DisposeAsync()
    {
        await _harness.Stop();
        await _provider.DisposeAsync();
    }

    [Fact]
    public async Task PublishAsync_SendsOrderPlacedToTheTriggerQueue_AndEnqueuesOneEventGridOutboxRow()
    {
        using var scope = _provider.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>();

        var orderPlaced = new OrderPlaced(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            Guid.NewGuid(),
            "customer-1",
            123.45m,
            [new OrderPlacedLineItem(Guid.NewGuid(), 2, 61.72m)]);

        await bus.PublishAsync(orderPlaced, _harness.CancellationToken);

        // PublishAsync has already completed (every Send call awaited inside it), so the
        // synchronous snapshot is sufficient here -- no need for the live-tailing SelectAsync,
        // which waits for messages and would hang since nothing else is going to be sent.
        var sent = Assert.Single(_harness.Sent.Select<OrderPlaced>(_harness.CancellationToken).ToList());
        Assert.Equal("order-placed-trigger", sent.Context.DestinationAddress!.AbsolutePath.TrimStart('/'));

        var enqueued = Assert.Single(_eventGridWriter.Enqueued);
        Assert.Equal(orderPlaced.EventId, enqueued.EventId);
        Assert.Equal(OrderPlacedNotificationV1.CloudEventType, enqueued.Type);
    }

    [Fact]
    public async Task PublishAsync_FlaggedOrderPlaced_SendsNothingToServiceBus_ButStillEnqueuesEventGrid()
    {
        using var scope = _provider.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>();

        var orderPlaced = new OrderPlaced(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            Guid.NewGuid(),
            "customer-1",
            5000m,
            [new OrderPlacedLineItem(Guid.NewGuid(), 1, 5000m)],
            RequiresReview: true);

        await bus.PublishAsync(orderPlaced, _harness.CancellationToken);

        Assert.Empty(_harness.Sent.Select<OrderPlaced>(_harness.CancellationToken).ToList());
        var enqueued = Assert.Single(_eventGridWriter.Enqueued);
        Assert.Equal(orderPlaced.EventId, enqueued.EventId);
    }
}
