using System.Diagnostics;
using System.Text.Json.Nodes;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using BuildingBlocks.Messaging;
using Integration.EventBus.Commands;
using MassTransit;
using MeshLoom.Testing;
using OrderFulfillment.Orchestrator.Messaging;

namespace OrderFulfillment.Tests;

/// <summary>
/// Guards for docs/architecture.md section 2c: the orchestrator's hand-written envelope helper
/// against a real MassTransit 8 bus (the workers' library and version) on the pinned emulator, in
/// both directions. The Service Bus trigger hands a function the same ServiceBusReceivedMessage a
/// ServiceBusReceiver returns, so reading it here is what the triggered functions do.
/// </summary>
[Collection(ServiceBusEmulatorCollection.Name)]
public sealed class MassTransitEnvelopeCompatibilityTests(ServiceBusEmulatorFixture fixture)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task MessageSentByMassTransit_IsReadByTheEnvelopeHelper()
    {
        var orderId = Guid.NewGuid();
        var command = new ArrangeShipment(Guid.NewGuid(), orderId, "Ada Lovelace", "1 Analytical Way");

        // The bus owns (and on stop disposes) the client it's given.
        var bus = CreateBus(new ServiceBusClient(fixture.ConnectionString));
        await bus.StartAsync();
        try
        {
            var endpoint = await bus.GetSendEndpoint(new Uri("queue:fulfillment-replies"));
            await endpoint.Send(command, send => send.CorrelationId = orderId);
        }
        finally
        {
            await bus.StopAsync();
        }

        // A client of its own: stopping the bus disposed the one it was given.
        await using var receiveClient = new ServiceBusClient(fixture.ConnectionString);
        await using var receiver = receiveClient.CreateReceiver("fulfillment-replies");
        var received = await ReceiveMatchingAsync(receiver, orderId);

        Assert.Equal(MassTransitEnvelope.ContentType, received.ContentType);
        var envelope = MassTransitEnvelope.Read(received.Body);
        Assert.True(envelope.Is<ArrangeShipment>());
        Assert.Equal(orderId, envelope.CorrelationId);
        Assert.Equal(command, envelope.MessageAs<ArrangeShipment>());
    }

    [Fact]
    public async Task CommandSentWithTheEnvelopeHelper_IsConsumedByAMassTransitConsumer()
    {
        var orderId = Guid.NewGuid();
        var command = new ChargePayment(Guid.NewGuid(), orderId, 123.45m, "pm_test_4242", "Ada Lovelace", "1 Analytical Way");
        var consumed = new TaskCompletionSource<ConsumeContext<ChargePayment>>(TaskCreationOptions.RunContinuationsAsynchronously);

        var bus = CreateBus(new ServiceBusClient(fixture.ConnectionString), cfg => cfg.ReceiveEndpoint(ChargePayment.QueueName, e =>
        {
            e.ConfigureConsumeTopology = false;
            e.PublishFaults = false;
            e.Handler<ChargePayment>(context =>
            {
                if (context.Message.OrderId == orderId)
                {
                    consumed.TrySetResult(context);
                }

                return Task.CompletedTask;
            });
        }));
        await bus.StartAsync();
        try
        {
            await using var sendClient = new ServiceBusClient(fixture.ConnectionString);
            await using var sender = new ServiceBusCommandSender(sendClient, TimeProvider.System);
            await sender.SendAsync(ChargePayment.QueueName, command, orderId, timeToLive: null, CancellationToken.None);

            var context = await consumed.Task.WaitAsync(Timeout);
            Assert.Equal(command, context.Message);
            Assert.Equal(orderId, context.CorrelationId);
            Assert.Equal(command.CommandId, context.MessageId);
        }
        finally
        {
            await bus.StopAsync();
        }
    }

    /// <summary>
    /// Milestone 6 probe, write side: MassTransit 8.5.10 puts its send span's W3C id in the native
    /// Diagnostic-Id application property (and in MT-Activity-Id, as an application property and
    /// in the envelope's headers). No "traceparent" is written anywhere. MassTransit only creates
    /// the span when something listens to its ActivitySource, which the OpenTelemetry setup does.
    /// </summary>
    [Fact]
    public async Task MessageSentByMassTransit_CarriesTheSendersTrace_InDiagnosticId()
    {
        using var listening = new ActivityCapture("MassTransit", "MeshLoom.Tests");
        var orderId = Guid.NewGuid();
        var bus = CreateBus(new ServiceBusClient(fixture.ConnectionString));
        await bus.StartAsync();
        ActivityTraceId senderTrace;
        try
        {
            using var parent = ActivityCapture.Source.StartActivity("sender")!;
            senderTrace = parent.TraceId;
            var endpoint = await bus.GetSendEndpoint(new Uri("queue:fulfillment-replies"));
            await endpoint.Send(new ArrangeShipment(Guid.NewGuid(), orderId, "Ada Lovelace", "1 Analytical Way"), send => send.CorrelationId = orderId);
        }
        finally
        {
            await bus.StopAsync();
        }

        await using var receiveClient = new ServiceBusClient(fixture.ConnectionString);
        await using var receiver = receiveClient.CreateReceiver("fulfillment-replies");
        var received = await ReceiveMatchingAsync(receiver, orderId);

        var diagnosticId = Assert.IsType<string>(received.ApplicationProperties["Diagnostic-Id"]);
        Assert.Equal(senderTrace, ActivityContext.Parse(diagnosticId, null).TraceId);
        Assert.Equal(diagnosticId, received.ApplicationProperties["MT-Activity-Id"]);
        Assert.False(received.ApplicationProperties.ContainsKey("traceparent"));
        var headers = JsonNode.Parse(received.Body.ToString())!["headers"]!.AsObject();
        Assert.Equal(diagnosticId, headers["MT-Activity-Id"]!.GetValue<string>());
        Assert.False(headers.ContainsKey("traceparent"));
    }

    /// <summary>
    /// Milestone 6 probe, read side: MassTransit's Service Bus receive continues the trace in the
    /// Diagnostic-Id (or MT-Activity-Id) application property, and ignores trace context that is
    /// only in the envelope's headers or in a "traceparent" application property: those messages
    /// start a new trace. So the orchestrator's envelope must write the application properties.
    /// </summary>
    [Fact]
    public async Task MassTransitConsumer_ContinuesTheTraceInDiagnosticId_AndIgnoresEnvelopeHeaders()
    {
        using var listening = new ActivityCapture("MassTransit");
        var consumedIn = new System.Collections.Concurrent.ConcurrentDictionary<Guid, ActivityTraceId>();
        var bus = CreateBus(new ServiceBusClient(fixture.ConnectionString), cfg => cfg.ReceiveEndpoint(ChargePayment.QueueName, e =>
        {
            e.ConfigureConsumeTopology = false;
            e.PublishFaults = false;
            e.Handler<ChargePayment>(context =>
            {
                consumedIn[context.Message.OrderId] = Activity.Current?.TraceId ?? default;
                return Task.CompletedTask;
            });
        }));
        await bus.StartAsync();
        try
        {
            await using var client = new ServiceBusClient(fixture.ConnectionString);
            await using var sender = client.CreateSender(ChargePayment.QueueName);
            var carriers = new[] { "Diagnostic-Id", "MT-Activity-Id", "envelope:MT-Activity-Id", "envelope:traceparent", "traceparent" };
            var sent = new Dictionary<string, (Guid OrderId, ActivityTraceId Trace)>();
            foreach (var carrier in carriers)
            {
                var orderId = Guid.NewGuid();
                var trace = ActivityTraceId.CreateRandom();
                var traceParent = $"00-{trace}-{ActivitySpanId.CreateRandom()}-01";
                var message = MassTransitEnvelope.Create(new ChargePayment(Guid.NewGuid(), orderId, 1m, null, "Ada Lovelace", "1 Analytical Way"), ChargePayment.QueueName, orderId, Guid.NewGuid(), DateTimeOffset.UtcNow);
                if (carrier.StartsWith("envelope:", StringComparison.Ordinal))
                {
                    var envelope = JsonNode.Parse(message.Body.ToString())!;
                    envelope["headers"]![carrier["envelope:".Length..]] = traceParent;
                    message.Body = BinaryData.FromString(envelope.ToJsonString());
                }
                else
                {
                    message.ApplicationProperties[carrier] = traceParent;
                }

                await sender.SendMessageAsync(message);
                sent[carrier] = (orderId, trace);
            }

            var deadline = DateTime.UtcNow + Timeout;
            while (consumedIn.Count < carriers.Length && DateTime.UtcNow < deadline)
            {
                await Task.Delay(200);
            }

            Assert.Equal(sent["Diagnostic-Id"].Trace, consumedIn[sent["Diagnostic-Id"].OrderId]);
            Assert.Equal(sent["MT-Activity-Id"].Trace, consumedIn[sent["MT-Activity-Id"].OrderId]);
            foreach (var ignored in new[] { "envelope:MT-Activity-Id", "envelope:traceparent", "traceparent" })
            {
                var (orderId, trace) = sent[ignored];
                Assert.NotEqual(default, consumedIn[orderId]);
                Assert.NotEqual(trace, consumedIn[orderId]);
            }
        }
        finally
        {
            await bus.StopAsync();
        }
    }

    private IBusControl CreateBus(ServiceBusClient client, Action<IServiceBusBusFactoryConfigurator>? configure = null)
    {
        ServiceBusEmulatorSupport.LowerEntityDefaultsForEmulator();
        var admin = new ServiceBusAdministrationClient(fixture.AdminConnectionString);
        return Bus.Factory.CreateUsingAzureServiceBus(cfg =>
        {
            cfg.Host(new Uri("sb://servicebus-emulator"), client, admin);
            configure?.Invoke(cfg);
        });
    }

    private static async Task<ServiceBusReceivedMessage> ReceiveMatchingAsync(ServiceBusReceiver receiver, Guid correlationId)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < deadline)
        {
            var message = await receiver.ReceiveMessageAsync(deadline - DateTime.UtcNow);
            if (message is null)
            {
                break;
            }

            await receiver.CompleteMessageAsync(message);
            if (MassTransitEnvelope.Read(message.Body).CorrelationId == correlationId)
            {
                return message;
            }
        }

        throw new TimeoutException($"No message with correlation id {correlationId} arrived.");
    }
}
