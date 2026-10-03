using BuildingBlocks.Messaging.Workers;
using Integration.EventBus.Commands;
using MassTransit;
using Microsoft.Extensions.Options;

namespace Workers.Inventory.Consumers;

/// <summary>
/// Applies the shared worker pipeline (<see cref="WorkerConsumerPipeline"/>: dead-letter alert,
/// delayed redelivery, retries, in-memory outbox) to <see cref="ReserveInventoryConsumer"/>, both
/// on the real Service Bus endpoint (Program.cs) and in the MassTransit test harness.
/// </summary>
public sealed class ReserveInventoryConsumerDefinition : ConsumerDefinition<ReserveInventoryConsumer>
{
    private readonly WorkerOptions _options;

    public ReserveInventoryConsumerDefinition(IOptions<WorkerOptions> options)
    {
        _options = options.Value;
        EndpointName = _options.InventoryQueue;
    }

    protected override void ConfigureConsumer(
        IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<ReserveInventoryConsumer> consumerConfigurator,
        IRegistrationContext context) =>
        consumerConfigurator.UseWorkerPipeline(
            endpointConfigurator,
            context,
            _options.InventoryQueue,
            _options,
            consumeContext => consumeContext.TryGetMessage<ReserveInventory>(out var message) ? message.Message.OrderId : null);
}

/// <summary>The same pipeline for <see cref="ReleaseInventoryConsumer"/>, on the same queue.</summary>
public sealed class ReleaseInventoryConsumerDefinition : ConsumerDefinition<ReleaseInventoryConsumer>
{
    private readonly WorkerOptions _options;

    public ReleaseInventoryConsumerDefinition(IOptions<WorkerOptions> options)
    {
        _options = options.Value;
        EndpointName = _options.InventoryQueue;
    }

    protected override void ConfigureConsumer(
        IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<ReleaseInventoryConsumer> consumerConfigurator,
        IRegistrationContext context) =>
        consumerConfigurator.UseWorkerPipeline(
            endpointConfigurator,
            context,
            _options.InventoryQueue,
            _options,
            consumeContext => consumeContext.TryGetMessage<ReleaseInventory>(out var message) ? message.Message.OrderId : null);
}
