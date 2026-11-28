using System.Collections.Concurrent;
using System.Diagnostics;
using BuildingBlocks.Messaging.Workers;
using MassTransit;
using MassTransit.Testing;
using MeshLoom.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace BuildingBlocks.Messaging.Tests;

/// <summary>
/// Milestone 6 part 5: the worker pipeline tags MassTransit's consume span (the span current
/// inside the consumer) with order.id, from the same OrderId extractor the dead-letter alert
/// uses, falling back to the CorrelationId. A message with neither is consumed untagged. Through
/// the public <see cref="WorkerConsumerPipeline.UseWorkerPipeline{TConsumer}"/> on MassTransit's
/// in-memory test harness; no transport, no container.
/// </summary>
public sealed class OrderTagConsumerFilterTests
{
    [Fact]
    public async Task TheConsumeSpan_CarriesTheOrderId_FromTheExtractor()
    {
        using var capture = new ActivityCapture("MassTransit");
        await using var bus = await TestBus.StartAsync();
        var orderId = Guid.NewGuid();

        await bus.SendAsync(new OrderMessage(orderId));

        var seen = Assert.Single(bus.Seen);
        Assert.Equal(orderId.ToString(), seen.OrderTag);
        Assert.NotNull(seen.SpanName);
    }

    [Fact]
    public async Task WithoutAnOrderIdInTheMessage_TheCorrelationIdIsUsed()
    {
        using var capture = new ActivityCapture("MassTransit");
        await using var bus = await TestBus.StartAsync();
        var correlationId = Guid.NewGuid();

        await bus.SendAsync(new NoOrderMessage("hello"), correlationId);

        Assert.Equal(correlationId.ToString(), Assert.Single(bus.Seen).OrderTag);
    }

    [Fact]
    public async Task AMessageWithNoOrderId_IsConsumedUntagged_WithoutAnException()
    {
        using var capture = new ActivityCapture("MassTransit");
        await using var bus = await TestBus.StartAsync();

        await bus.SendAsync(new NoOrderMessage("hello"));

        var seen = Assert.Single(bus.Seen);
        Assert.NotNull(seen.SpanName);
        Assert.Null(seen.OrderTag);
        Assert.False(await bus.Harness.Consumed.Any<NoOrderMessage>(m => m.Exception is not null));
    }

    public sealed record OrderMessage(Guid OrderId);

    public sealed record NoOrderMessage(string Note);

    /// <summary>What the consumer saw: the current span's name and its order.id tag.</summary>
    public sealed record Seen(string? SpanName, string? OrderTag);

    public sealed class OrderConsumer(ConcurrentQueue<Seen> seen) : IConsumer<OrderMessage>, IConsumer<NoOrderMessage>
    {
        public Task Consume(ConsumeContext<OrderMessage> context) => Record();

        public Task Consume(ConsumeContext<NoOrderMessage> context) => Record();

        private Task Record()
        {
            seen.Enqueue(new Seen(Activity.Current?.DisplayName, Activity.Current?.GetTagItem("order.id") as string));
            return Task.CompletedTask;
        }
    }

    public sealed class OrderConsumerDefinition : ConsumerDefinition<OrderConsumer>
    {
        public const string Queue = "order-tag-tests";

        public OrderConsumerDefinition() => EndpointName = Queue;

        protected override void ConfigureConsumer(
            IReceiveEndpointConfigurator endpointConfigurator,
            IConsumerConfigurator<OrderConsumer> consumerConfigurator,
            IRegistrationContext context) =>
            consumerConfigurator.UseWorkerPipeline(
                endpointConfigurator,
                context,
                Queue,
                new WorkerEndpointOptions { DelayedRedeliveryIntervals = [TimeSpan.FromMilliseconds(50)] },
                consumeContext => consumeContext.TryGetMessage<OrderMessage>(out var message) ? message.Message.OrderId : null);
    }

    private sealed class TestBus : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;

        private TestBus(ServiceProvider provider, ConcurrentQueue<Seen> seen)
        {
            _provider = provider;
            Harness = provider.GetRequiredService<ITestHarness>();
            SeenQueue = seen;
        }

        public ITestHarness Harness { get; }

        public IReadOnlyList<Seen> Seen => SeenQueue.ToList();

        private ConcurrentQueue<Seen> SeenQueue { get; }

        public static async Task<TestBus> StartAsync()
        {
            var seen = new ConcurrentQueue<Seen>();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(seen);
            services.AddMassTransitTestHarness(x =>
            {
                x.SetTestTimeouts(testTimeout: TimeSpan.FromSeconds(20), testInactivityTimeout: TimeSpan.FromSeconds(1));
                x.AddConsumer<OrderConsumer, OrderConsumerDefinition>();
            });

            var bus = new TestBus(services.BuildServiceProvider(validateScopes: true), seen);
            await bus.Harness.Start();
            return bus;
        }

        public async Task SendAsync<T>(T message, Guid? correlationId = null)
            where T : class
        {
            var endpoint = await Harness.Bus.GetSendEndpoint(new Uri($"queue:{OrderConsumerDefinition.Queue}"));
            await endpoint.Send(message, send => send.CorrelationId = correlationId);
            await Harness.InactivityTask;
        }

        public async ValueTask DisposeAsync()
        {
            await Harness.Stop();
            await _provider.DisposeAsync();
        }
    }
}
