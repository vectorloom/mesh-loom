using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace Orders.Api.Tests;

/// <summary>
/// Settles docs/architecture.md section 2a's management-API question with evidence, not just
/// "the call didn't throw" (the old Diagnose_AdminClient_CanCreateArbitraryTempQueue): a queue
/// created at runtime through ServiceBusAdministrationClient must be readable back by name,
/// actually carry a message end to end, and be deletable. Pinned to the emulator tag in
/// TestImages.ServiceBusEmulator, so an upgrade that changes this behavior fails here.
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class ServiceBusEmulatorManagementApiTests(OrdersApiFixture fixture)
{
    [Fact]
    public async Task RuntimeCreatedQueue_CanBeReadBack_CarriesAMessage_AndIsDeleted()
    {
        var admin = new ServiceBusAdministrationClient(fixture.ServiceBusAdminConnectionString);
        var queueName = $"mgmt-probe-{Guid.NewGuid():N}";

        await admin.CreateQueueAsync(queueName);
        try
        {
            var queue = await admin.GetQueueAsync(queueName);
            Assert.Equal(queueName, queue.Value.Name);

            await using var client = new ServiceBusClient(fixture.ServiceBusConnectionString);
            await using var sender = client.CreateSender(queueName);
            await sender.SendMessageAsync(new ServiceBusMessage("management-api-probe"));

            await using var receiver = client.CreateReceiver(queueName);
            var message = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(message);
            Assert.Equal("management-api-probe", message!.Body.ToString());
            await receiver.CompleteMessageAsync(message);
        }
        finally
        {
            await admin.DeleteQueueAsync(queueName);
        }

        Assert.False((await admin.QueueExistsAsync(queueName)).Value);
    }
}
