namespace BuildingBlocks.Messaging;

/// <summary>
/// MassTransit v8 has no built-in Azure Service Bus emulator mode (that shipped in v9, a paid
/// release -- MassTransit/MassTransit#5689). <see cref="ServiceBusBusConfiguratorExtensions.UseServiceBusEmulatorHost"/>
/// instead uses the custom-clients Host(uri, ServiceBusClient, ServiceBusAdministrationClient)
/// overload with a client per connection string. Note the emulator does NOT implement the
/// management API: its HTTP port (5300) serves /health only and answers every other path with a
/// generic Atom feed, so the administration client cannot actually query or create entities
/// (verified against GetQueueAsync). Entities must be pre-provisioned via
/// infra/servicebus-config/Config.json. Both directions are verified against the emulator (see
/// docs/architecture.md section 2a): the send path (order POST -> outbox -> queue) and the
/// receive path (a consumer on a pre-provisioned queue starts and consumes a message). The
/// emulator also enforces a 1-hour ceiling on entity time-to-live/auto-delete, far below
/// MassTransit's defaults (366 days), so any queue MassTransit tries to verify is rejected until
/// these are lowered. Applied once per process, before the bus is configured.
/// </summary>
public static class ServiceBusEmulatorSupport
{
    private static readonly TimeSpan EmulatorEntityQuota = TimeSpan.FromMinutes(55);

    private static int _applied;

    public static void LowerEntityDefaultsForEmulator()
    {
        if (Interlocked.Exchange(ref _applied, 1) != 0)
        {
            return;
        }

        MassTransit.AzureServiceBusTransport.Defaults.DefaultMessageTimeToLive = EmulatorEntityQuota;
        MassTransit.AzureServiceBusTransport.Defaults.BasicMessageTimeToLive = EmulatorEntityQuota;
        MassTransit.AzureServiceBusTransport.Defaults.AutoDeleteOnIdle = EmulatorEntityQuota;
    }
}
