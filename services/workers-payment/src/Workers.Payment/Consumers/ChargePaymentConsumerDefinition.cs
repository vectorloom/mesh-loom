using BuildingBlocks.Messaging.Workers;
using Integration.EventBus.Commands;
using MassTransit;
using Microsoft.Extensions.Options;

namespace Workers.Payment.Consumers;

/// <summary>
/// Applies the shared worker pipeline (<see cref="WorkerConsumerPipeline"/>: dead-letter alert,
/// delayed redelivery, retries, in-memory outbox) to <see cref="ChargePaymentConsumer"/>, both on
/// the real Service Bus endpoint (Program.cs) and in the MassTransit test harness.
/// </summary>
public sealed class ChargePaymentConsumerDefinition : ConsumerDefinition<ChargePaymentConsumer>
{
    private readonly WorkerOptions _options;

    public ChargePaymentConsumerDefinition(IOptions<WorkerOptions> options)
    {
        _options = options.Value;
        EndpointName = _options.PaymentQueue;
    }

    protected override void ConfigureConsumer(
        IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<ChargePaymentConsumer> consumerConfigurator,
        IRegistrationContext context) =>
        consumerConfigurator.UseWorkerPipeline(
            endpointConfigurator,
            context,
            _options.PaymentQueue,
            _options,
            consumeContext => consumeContext.TryGetMessage<ChargePayment>(out var message) ? message.Message.OrderId : null);
}

/// <summary>The same pipeline for <see cref="RefundPaymentConsumer"/>, on the same queue.</summary>
public sealed class RefundPaymentConsumerDefinition : ConsumerDefinition<RefundPaymentConsumer>
{
    private readonly WorkerOptions _options;

    public RefundPaymentConsumerDefinition(IOptions<WorkerOptions> options)
    {
        _options = options.Value;
        EndpointName = _options.PaymentQueue;
    }

    protected override void ConfigureConsumer(
        IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<RefundPaymentConsumer> consumerConfigurator,
        IRegistrationContext context) =>
        consumerConfigurator.UseWorkerPipeline(
            endpointConfigurator,
            context,
            _options.PaymentQueue,
            _options,
            consumeContext => consumeContext.TryGetMessage<RefundPayment>(out var message) ? message.Message.OrderId : null);
}
