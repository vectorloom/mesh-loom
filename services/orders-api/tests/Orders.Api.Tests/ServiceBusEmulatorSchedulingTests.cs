using System.Diagnostics;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace Orders.Api.Tests;

/// <summary>
/// Guard for the workers' delayed redelivery (docs/architecture.md section 2a). MassTransit's
/// UseDelayedRedelivery on Azure Service Bus re-sends a failed message to its own queue as a
/// native scheduled message (ScheduledEnqueueTime), with no topic and no separate scheduler. That
/// only works if the emulator holds a scheduled message back until its time. Probed on a
/// runtime-created queue with the Config.json queues' properties, so other tests' queues are
/// untouched. Pinned to the emulator tag in TestImages.ServiceBusEmulator, so an upgrade that
/// changes either finding below fails here.
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class ServiceBusEmulatorSchedulingTests(OrdersApiFixture fixture)
{
    private static readonly TimeSpan ScheduleDelay = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task ScheduledMessageOnAQueue_IsHeldUntilItsTime_ButCancellationIsNotHonored()
    {
        var admin = new ServiceBusAdministrationClient(fixture.ServiceBusAdminConnectionString);
        var queueName = $"schedule-probe-{Guid.NewGuid():N}";
        await admin.CreateQueueAsync(new CreateQueueOptions(queueName)
        {
            MaxDeliveryCount = 5,
            LockDuration = TimeSpan.FromMinutes(1),
            DefaultMessageTimeToLive = TimeSpan.FromMinutes(55),
        });

        try
        {
            await using var client = new ServiceBusClient(fixture.ServiceBusConnectionString);
            await using var sender = client.CreateSender(queueName);
            await using var receiver = client.CreateReceiver(queueName);

            // Open both AMQP links first. On a freshly started emulator that takes seconds, which
            // would otherwise eat into the window this test measures.
            await sender.SendMessageAsync(new ServiceBusMessage("warm-up"));
            var warmUp = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(warmUp);
            await receiver.CompleteMessageAsync(warmUp!);

            var stopwatch = Stopwatch.StartNew();
            var enqueueAt = DateTimeOffset.UtcNow + ScheduleDelay;
            await sender.ScheduleMessageAsync(new ServiceBusMessage("kept"), enqueueAt);
            var cancelledSequence = await sender.ScheduleMessageAsync(new ServiceBusMessage("cancelled"), enqueueAt);
            await sender.CancelScheduledMessageAsync(cancelledSequence);

            // Held back: nothing is receivable for the first half of the delay.
            Assert.Null(await receiver.ReceiveMessageAsync(ScheduleDelay / 2));

            var received = new List<string>();
            while (received.Count < 2 && stopwatch.Elapsed < ScheduleDelay + TimeSpan.FromSeconds(20))
            {
                var message = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(2));
                if (message is null)
                {
                    continue;
                }

                Assert.True(
                    stopwatch.Elapsed >= ScheduleDelay - TimeSpan.FromSeconds(1),
                    $"'{message.Body}' arrived after {stopwatch.Elapsed}, before its scheduled time ({ScheduleDelay}).");
                received.Add(message.Body.ToString());
                await receiver.CompleteMessageAsync(message);
            }

            Assert.Contains("kept", received);

            // Emulator 2.0.1 limitation: CancelScheduledMessageAsync succeeds and the message
            // disappears from peek, but it is still delivered at its scheduled time. Nothing here
            // relies on cancelling (MassTransit's delayed redelivery only ever schedules). If this
            // assertion starts failing, cancellation has been fixed: update section 2a.
            Assert.Contains("cancelled", received);
        }
        finally
        {
            await admin.DeleteQueueAsync(queueName);
        }
    }
}
