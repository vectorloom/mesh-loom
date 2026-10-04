using BuildingBlocks.Messaging.Workers;
using Integration.EventBus.Commands;
using MassTransit;
using Microsoft.Extensions.Options;

namespace Workers.Shipping.Consumers;

/// <summary>
/// Applies the shared worker pipeline (<see cref="WorkerConsumerPipeline"/>: dead-letter alert,
/// delayed redelivery, retries, in-memory outbox) to <see cref="ArrangeShipmentConsumer"/>, both
/// on the real Service Bus endpoint (Program.cs) and in the MassTransit test harness.
/// </summary>
public sealed class ArrangeShipmentConsumerDefinition : ConsumerDefinition<ArrangeShipmentConsumer>
{
    private readonly WorkerOptions _options;

    public ArrangeShipmentConsumerDefinition(IOptions<WorkerOptions> options)
    {
        _options = options.Value;
        EndpointName = _options.ShippingQueue;
    }

    protected override void ConfigureConsumer(
        IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<ArrangeShipmentConsumer> consumerConfigurator,
        IRegistrationContext context) =>
        consumerConfigurator.UseWorkerPipeline(
            endpointConfigurator,
            context,
            _options.ShippingQueue,
            _options,
            consumeContext => consumeContext.TryGetMessage<ArrangeShipment>(out var message) ? message.Message.OrderId : null);
}

/// <summary>The same pipeline for <see cref="CancelShipmentConsumer"/>, on the same queue.</summary>
public sealed class CancelShipmentConsumerDefinition : ConsumerDefinition<CancelShipmentConsumer>
{
    private readonly WorkerOptions _options;

    public CancelShipmentConsumerDefinition(IOptions<WorkerOptions> options)
    {
        _options = options.Value;
        EndpointName = _options.ShippingQueue;
    }

    protected override void ConfigureConsumer(
        IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<CancelShipmentConsumer> consumerConfigurator,
        IRegistrationContext context) =>
        consumerConfigurator.UseWorkerPipeline(
            endpointConfigurator,
            context,
            _options.ShippingQueue,
            _options,
            consumeContext => consumeContext.TryGetMessage<CancelShipment>(out var message) ? message.Message.OrderId : null);
}
