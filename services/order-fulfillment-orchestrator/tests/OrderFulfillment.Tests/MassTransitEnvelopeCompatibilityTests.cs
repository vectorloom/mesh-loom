using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using BuildingBlocks.Messaging;
using Integration.EventBus.Commands;
using MassTransit;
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
