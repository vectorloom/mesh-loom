using BuildingBlocks.Messaging.Workers;
using Integration.EventBus.Commands;
using LegacyErp.Contracts;
using MassTransit;
using Workers.Erp.Clients;
using Workers.Erp.Mapping;

namespace Workers.Erp.Consumers;

/// <summary>
/// The anti-corruption layer's consumer (Milestone 7b): map the completed order to the ERP's
/// record (<see cref="ErpOrderRecordMapper"/>), POST it to LegacyErp.Adapter, done. No reply: the
/// saga sent this and finished, so nothing waits for it, and the ERP can never delay, fail or
/// compensate an order.
/// <list type="bullet">
/// <item>A 200, whether the record was stored now or replayed, completes the message: a
/// redelivered or resubmitted command maps to the same record, which the ERP replays.</item>
/// <item>A 409 (the ERP holds a different record for the order) or a command that can't be mapped
/// is non-transient: dead-lettered at once, with MessageDeadLettered, for a person to look at.</item>
/// <item>5xx, an unreachable adapter or a timeout go through the shared pipeline's retries and
/// delayed redeliveries (30 s, 2 min, 5 min), then the dead-letter queue.</item>
/// </list>
/// </summary>
public sealed class SubmitOrderToErpConsumer(LegacyErpClient erp, ILogger<SubmitOrderToErpConsumer> logger) : IConsumer<SubmitOrderToErp>
{
    public async Task Consume(ConsumeContext<SubmitOrderToErp> context)
    {
        var command = context.Message;

        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["OrderId"] = command.OrderId,
            ["CorrelationId"] = context.CorrelationId,
        });

        SubmitOrderRecordRequest record;
        try
        {
            record = ErpOrderRecordMapper.Map(command);
        }
        catch (ErpMappingException ex)
        {
            // The worker pipeline skips retries and redeliveries for this exception type only.
            throw new NonTransientDownstreamException($"Order {command.OrderId} can't be mapped to an ERP record: {ex.Message}");
        }

        var receipt = await erp.SubmitAsync(record, context.CancellationToken);
        if (receipt.RCPT_CD == OrderRecordFormat.ReceiptDuplicate)
        {
            logger.LogInformation(ErpLogEvents.OrderAlreadyInErp, "OrderAlreadyInErp: the ERP already held order {OrderId}'s record; nothing changed.", command.OrderId);
            return;
        }

        logger.LogInformation(
            ErpLogEvents.OrderRecordedInErp,
            "OrderRecordedInErp: recorded order {OrderId} in the ERP (total {TotalAmount}, ordered {OrderDate}).",
            command.OrderId,
            record.TOT_AMT,
            record.ORDR_DT);
    }
}

/// <summary>
/// Applies the shared worker pipeline (<see cref="WorkerConsumerPipeline"/>: dead-letter alert,
/// delayed redelivery, retries, in-memory outbox, order.id on the consume span) to
/// <see cref="SubmitOrderToErpConsumer"/>, both on the real Service Bus endpoint (Program.cs) and
/// in the MassTransit test harness.
/// </summary>
public sealed class SubmitOrderToErpConsumerDefinition : ConsumerDefinition<SubmitOrderToErpConsumer>
{
    private readonly WorkerOptions _options;

    public SubmitOrderToErpConsumerDefinition(Microsoft.Extensions.Options.IOptions<WorkerOptions> options)
    {
        _options = options.Value;
        EndpointName = _options.ErpQueue;
    }

    protected override void ConfigureConsumer(
        IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<SubmitOrderToErpConsumer> consumerConfigurator,
        IRegistrationContext context) =>
        consumerConfigurator.UseWorkerPipeline(
            endpointConfigurator,
            context,
            _options.ErpQueue,
            _options,
            consumeContext => consumeContext.TryGetMessage<SubmitOrderToErp>(out var message) ? message.Message.OrderId : null);
}
