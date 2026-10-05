using Azure.Messaging.ServiceBus;
using Integration.EventBus.Replies;
using Microsoft.Azure.Functions.Worker;
using Microsoft.DurableTask.Client;
using OrderFulfillment.Orchestrator.Messaging;
using OrderFulfillment.Orchestrator.Saga;

namespace OrderFulfillment.Orchestrator.Functions;

/// <summary>
/// The saga's two Service Bus-triggered entry points (docs/architecture.md section 2c: triggers
/// work against the pinned emulator with a UseDevelopmentEmulator=true connection string). Both
/// read MassTransit's envelope with <see cref="MassTransitEnvelope"/>, including the trace context
/// the message carried (the host has already made it the invocation's parent; section 2d).
/// <para>
/// Isolated functions always auto-complete: returning completes the message, and throwing
/// abandons it, so Service Bus redelivers it until the queue's MaxDeliveryCount (5, Config.json)
/// dead-letters it natively. The decisions live in <see cref="FulfillmentStarter"/> and
/// <see cref="ReplyRelay"/>, which are unit-tested.
/// </para>
/// </summary>
public sealed class ServiceBusFunctions(FulfillmentStarter starter, ReplyRelay relay)
{
    [Function("StartFulfillment")]
    public Task StartFulfillment(
        [ServiceBusTrigger(OrchestratorSettings.OrderPlacedTriggerQueue, Connection = OrchestratorSettings.ServiceBusConnection)]
        ServiceBusReceivedMessage message,
        [DurableClient] DurableTaskClient client,
        CancellationToken cancellationToken) =>
        starter.StartAsync(new DurableClientGateway(client), MassTransitEnvelope.Read(message), cancellationToken);

    [Function("RelayFulfillmentReply")]
    public Task RelayFulfillmentReply(
        [ServiceBusTrigger(FulfillmentReplies.QueueName, Connection = OrchestratorSettings.ServiceBusConnection)]
        ServiceBusReceivedMessage message,
        [DurableClient] DurableTaskClient client,
        CancellationToken cancellationToken) =>
        relay.RelayAsync(new DurableClientGateway(client), MassTransitEnvelope.Read(message), cancellationToken);
}
