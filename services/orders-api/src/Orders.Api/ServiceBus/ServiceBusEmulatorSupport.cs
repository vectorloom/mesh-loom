namespace Orders.Api.ServiceBus;

/// <summary>
/// MassTransit v8 has no built-in Azure Service Bus emulator mode (that shipped in v9, a paid
/// release -- MassTransit/MassTransit#5689). Reaching the emulator instead requires the
/// custom-clients Host(uri, ServiceBusClient, ServiceBusAdministrationClient) overload, handing
/// MassTransit its own data-plane and management-plane clients (the emulator serves the
/// management plane on its own port, 5300 -- see docs/architecture.md and
/// infra/docker-compose.yml). The emulator also enforces a 1-hour ceiling on entity
/// time-to-live/auto-delete, far below MassTransit's defaults (366 days), so any queue
/// MassTransit tries to verify is rejected until these are lowered. Applied once per process;
/// see Program.cs, which only calls this when actually configuring the emulator connection.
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
