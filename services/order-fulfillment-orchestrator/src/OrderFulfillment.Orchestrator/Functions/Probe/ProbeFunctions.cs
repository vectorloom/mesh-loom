using System.Net;
using Azure.Messaging.ServiceBus;
using Integration.EventBus.Commands;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.DurableTask;
using Microsoft.DurableTask.Client;
using Microsoft.Extensions.Logging;
using OrderFulfillment.Orchestrator.Messaging;

namespace OrderFulfillment.Orchestrator.Functions.Probe;

/// <summary>
/// Milestone 4 part 1 probe, removed when the saga lands (part 3). Proves, against the compose
/// stack, the three things the saga is built on (docs/architecture.md section 2c):
/// <list type="number">
/// <item>a Service Bus-triggered function receives from a queue on the pinned emulator and can
/// read MassTransit's envelope;</item>
/// <item>a command sent from inside a function in MassTransit's envelope is consumed by a real
/// worker;</item>
/// <item>a Durable orchestration with an activity runs on net10.0 against Azurite.</item>
/// </list>
/// The HTTP functions are anonymous because they exist only for this probe.
/// </summary>
public sealed class ProbeFunctions(ICommandSender commandSender, ILogger<ProbeFunctions> logger)
{
    [Function(nameof(ProbeServiceBusTrigger))]
    public void ProbeServiceBusTrigger(
        [ServiceBusTrigger(OrchestratorSettings.FulfillmentRepliesQueue, Connection = OrchestratorSettings.ServiceBusConnection)]
        ServiceBusReceivedMessage message)
    {
        var envelope = MassTransitEnvelope.Read(message.Body);
        logger.LogInformation(
            "ProbeReceived: {MessageTypes} message {MessageId} (correlation {CorrelationId}, content type {ContentType}, delivery {DeliveryCount}) from {Queue}.",
            string.Join(",", envelope.MessageTypes),
            envelope.MessageId,
            envelope.CorrelationId,
            message.ContentType,
            message.DeliveryCount,
            OrchestratorSettings.FulfillmentRepliesQueue);
    }

    /// <summary>Sends a ChargePayment for an existing order to payment-queue, the way
    /// Workers.Inventory does, so Workers.Payment's reaction shows the envelope was consumed.</summary>
    [Function(nameof(ProbeSendChargePayment))]
    public async Task<HttpResponseData> ProbeSendChargePayment(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "probe/charge-payment")] HttpRequestData request,
        CancellationToken cancellationToken)
    {
        var command = await request.ReadFromJsonAsync<ChargePayment>(cancellationToken)
            ?? throw new InvalidOperationException("A ChargePayment body is required.");
        await commandSender.SendAsync(ChargePayment.QueueName, command, command.OrderId, cancellationToken);
        logger.LogInformation("ProbeSent: ChargePayment {CommandId} for order {OrderId} to {Queue}.", command.CommandId, command.OrderId, ChargePayment.QueueName);
        return request.CreateResponse(HttpStatusCode.Accepted);
    }

    [Function(nameof(ProbeStartOrchestration))]
    public static async Task<HttpResponseData> ProbeStartOrchestration(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "probe/orchestrations")] HttpRequestData request,
        [DurableClient] DurableTaskClient client)
    {
        var instanceId = await client.ScheduleNewOrchestrationInstanceAsync(nameof(ProbeOrchestration), "net10");
        var response = request.CreateResponse(HttpStatusCode.Accepted);
        await response.WriteStringAsync(instanceId);
        return response;
    }

    [Function(nameof(ProbeOrchestration))]
    public static async Task<string> ProbeOrchestration([OrchestrationTrigger] TaskOrchestrationContext context)
    {
        var greeting = await context.CallActivityAsync<string>(nameof(ProbeActivity), context.GetInput<string>());
        return $"{greeting} at {context.CurrentUtcDateTime:O}";
    }

    [Function(nameof(ProbeActivity))]
    public static string ProbeActivity([ActivityTrigger] string runtime) =>
        $"activity ran on {runtime} ({Environment.Version})";
}
