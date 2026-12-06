using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using BuildingBlocks.Messaging;
using Integration.EventBus.Commands;
using MassTransit;
using OrderFulfillment.Orchestrator.Messaging;

namespace OrderFulfillment.Tests;

/// <summary>
/// Milestone 4b probe, kept as guards (docs/architecture.md section 2a): per-message time-to-live on
/// the pinned Service Bus emulator, dead-lettering on expiration, and what MassTransit's delayed
/// redelivery does to a message's time-to-live. Each assertion pins today's behavior, so an
/// emulator or MassTransit upgrade that changes it fails here.
/// </summary>
[Collection(ServiceBusEmulatorCollection.Name)]
public sealed class ServiceBusEmulatorTtlTests(ServiceBusEmulatorFixture fixture)
{
    private static readonly TimeSpan ShortTtl = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task PerMessageTtl_ExpiresTheMessage_AndWithoutDeadLetteringItIsGone()
    {
        var queue = await CreateQueueAsync(deadLetterOnExpiration: false);
        await using var client = new ServiceBusClient(fixture.ConnectionString);
        await using var sender = client.CreateSender(queue);
        await using var receiver = client.CreateReceiver(queue);
        await using var dlq = client.CreateReceiver(queue, new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter });
        await receiver.PeekMessageAsync(); // open the links first (the probing trap above)
        await dlq.PeekMessageAsync();

        await sender.SendMessageAsync(new ServiceBusMessage("expires") { TimeToLive = ShortTtl });
        await Task.Delay(ShortTtl * 2);

        Assert.Null(await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(3)));
        Assert.Null(await dlq.ReceiveMessageAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task DeadLetteringOnMessageExpiration_MovesTheExpiredMessageToTheDlq()
    {
        var queue = await CreateQueueAsync(deadLetterOnExpiration: true);
        await using var client = new ServiceBusClient(fixture.ConnectionString);
        await using var sender = client.CreateSender(queue);
        await using var receiver = client.CreateReceiver(queue);
        await using var dlq = client.CreateReceiver(queue, new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter });
        await receiver.PeekMessageAsync();
        await dlq.PeekMessageAsync();

        await sender.SendMessageAsync(new ServiceBusMessage("expires") { TimeToLive = ShortTtl });
        await Task.Delay(ShortTtl * 2);

        Assert.Null(await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(3)));
        var deadLettered = await dlq.ReceiveMessageAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(deadLettered);
        Assert.Equal("expires", deadLettered!.Body.ToString());
        Assert.Equal("TTLExpiredException", deadLettered.DeadLetterReason);
    }

    /// <summary>
    /// The command queues' settings, read back through the management API. Config.json sets
    /// DeadLetteringOnMessageExpiration, so an expired forward command lands in the DLQ, where the
    /// runbook says to discard it, instead of vanishing without a trace. erp-queue (Milestone 7b)
    /// has the same settings: its command carries no time-to-live of its own, but one left
    /// unconsumed past the queue's default (55 minutes, e.g. Workers.Erp down that long) is
    /// dead-lettered too, where the runbook says to resubmit it, rather than lost.
    /// </summary>
    [Theory]
    [InlineData("inventory-queue")]
    [InlineData("payment-queue")]
    [InlineData("shipping-queue")]
    [InlineData("erp-queue")]
    public async Task CommandQueues_DeadLetterExpiredMessages_WithTheSharedSettings(string queue)
    {
        var properties = (await new ServiceBusAdministrationClient(fixture.AdminConnectionString).GetQueueAsync(queue)).Value;

        Assert.True(properties.DeadLetteringOnMessageExpiration);
        Assert.Equal(5, properties.MaxDeliveryCount);
        Assert.Equal(TimeSpan.FromMinutes(1), properties.LockDuration);
        Assert.Equal(TimeSpan.FromMinutes(55), properties.DefaultMessageTimeToLive);
    }

    /// <summary>
    /// MassTransit's delayed redelivery re-sends a failed message as a new scheduled message. Without
    /// an expirationTime in the envelope, the copy gets the queue's default time-to-live: the
    /// original's is lost. With one (MassTransitEnvelope writes it whenever it sets a TTL), the copy
    /// keeps the original absolute expiry, its TTL being the time remaining.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedRedelivery_KeepsTheExpiry_OnlyWhenTheEnvelopeCarriesExpirationTime(bool envelopeExpiration)
    {
        var queue = await CreateQueueAsync(deadLetterOnExpiration: false);
        var deliveries = new List<(TimeSpan Ttl, DateTimeOffset ExpiresAt, DateTime? MassTransitExpiration)>();
        var secondDelivery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        ServiceBusEmulatorSupport.LowerEntityDefaultsForEmulator();
        var bus = Bus.Factory.CreateUsingAzureServiceBus(cfg =>
        {
            cfg.Host(new Uri("sb://servicebus-emulator"), new ServiceBusClient(fixture.ConnectionString), new ServiceBusAdministrationClient(fixture.AdminConnectionString));
            cfg.ReceiveEndpoint(queue, e =>
            {
                e.ConfigureConsumeTopology = false;
                e.PublishFaults = false;
                e.UseDelayedRedelivery(r => r.Intervals(TimeSpan.FromSeconds(2)));
                e.Handler<ChargePayment>(context =>
                {
                    var native = context.ReceiveContext.GetPayload<ServiceBusMessageContext>();
                    lock (deliveries)
                    {
                        deliveries.Add((native.TimeToLive, native.ExpiresAt, context.ExpirationTime));
                        if (deliveries.Count == 2)
                        {
                            secondDelivery.TrySetResult();
                            return Task.CompletedTask;
                        }
                    }

                    throw new InvalidOperationException("Fail the first delivery.");
                });
            });
        });

        var ttl = TimeSpan.FromMinutes(2);
        await bus.StartAsync();
        try
        {
            await using var client = new ServiceBusClient(fixture.ConnectionString);
            await using var sender = client.CreateSender(queue);
            var orderId = Guid.NewGuid();
            var command = new ChargePayment(Guid.NewGuid(), orderId, 1m, "pm_x", "A", "B");
            var message = envelopeExpiration
                ? MassTransitEnvelope.Create(command, queue, orderId, Guid.NewGuid(), DateTimeOffset.UtcNow, ttl)
                : MassTransitEnvelope.Create(command, queue, orderId, Guid.NewGuid(), DateTimeOffset.UtcNow);
            if (!envelopeExpiration)
            {
                message.TimeToLive = ttl; // native TTL only
            }

            await sender.SendMessageAsync(message);
            await secondDelivery.Task.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            await bus.StopAsync();
        }

        var (firstTtl, firstExpiry, _) = deliveries[0];
        var (copyTtl, copyExpiry, copyMassTransitExpiration) = deliveries[1];
        Assert.Equal(ttl, firstTtl);
        if (envelopeExpiration)
        {
            Assert.True(copyTtl < ttl, $"The copy's TTL ({copyTtl}) should be the time remaining.");
            Assert.InRange((copyExpiry - firstExpiry).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(1));
            Assert.NotNull(copyMassTransitExpiration);
        }
        else
        {
            Assert.Equal(TimeSpan.FromMinutes(55), copyTtl); // the queue default, not the original 2 min
            Assert.Null(copyMassTransitExpiration);
        }
    }

    private async Task<string> CreateQueueAsync(bool deadLetterOnExpiration)
    {
        var admin = new ServiceBusAdministrationClient(fixture.AdminConnectionString);
        var name = $"ttl-probe-{Guid.NewGuid():N}"[..30];
        await admin.CreateQueueAsync(new CreateQueueOptions(name)
        {
            DeadLetteringOnMessageExpiration = deadLetterOnExpiration,
            DefaultMessageTimeToLive = TimeSpan.FromMinutes(55),
            AutoDeleteOnIdle = TimeSpan.FromMinutes(55),
            LockDuration = TimeSpan.FromSeconds(30),
        });
        return name;
    }
}
