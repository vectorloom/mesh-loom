using BuildingBlocks.Messaging.Workers;
using Integration.EventBus.Events;
using MassTransit;
using Microsoft.Extensions.Options;

namespace Workers.Inventory.Consumers;

/// <summary>
/// Applies the shared worker pipeline (<see cref="WorkerConsumerPipeline"/>: dead-letter alert,
/// retries, in-memory outbox) to <see cref="OrderPlacedConsumer"/>, both on the real Service Bus
/// endpoint (Program.cs) and in the MassTransit test harness.
/// </summary>
public sealed class OrderPlacedConsumerDefinition : ConsumerDefinition<OrderPlacedConsumer>
{
    public const int RetryLimit = WorkerConsumerPipeline.RetryLimit;

    private readonly WorkerOptions _options;

    public OrderPlacedConsumerDefinition(IOptions<WorkerOptions> options)
    {
        _options = options.Value;
        EndpointName = _options.OrderPlacedQueue;
    }

    protected override void ConfigureConsumer(
        IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<OrderPlacedConsumer> consumerConfigurator,
        IRegistrationContext context) =>
        consumerConfigurator.UseWorkerPipeline(
            endpointConfigurator,
            context,
            _options.OrderPlacedQueue,
            _options,
            consumeContext => consumeContext.TryGetMessage<OrderPlaced>(out var message) ? message.Message.OrderId : null);
}
