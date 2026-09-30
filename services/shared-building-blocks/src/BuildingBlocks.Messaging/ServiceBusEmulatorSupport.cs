namespace BuildingBlocks.Messaging;

/// <summary>
/// MassTransit v8 has no built-in Azure Service Bus emulator mode (that shipped in v9, a paid
/// release -- MassTransit/MassTransit#5689). <see cref="ServiceBusBusConfiguratorExtensions.UseServiceBusEmulatorHost"/>
/// instead uses the custom-clients Host(uri, ServiceBusClient, ServiceBusAdministrationClient)
/// overload with a client per connection string; the administration client talks to the
/// emulator's HTTP port (5300), whose management API works on the pinned 2.0.1 image. Queues are
/// still pre-declared in infra/servicebus-config/Config.json as the reviewable source of truth
/// (docs/architecture.md section 2a). Both directions are verified against the emulator: the
/// send path (order POST -> outbox -> queue) and the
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
