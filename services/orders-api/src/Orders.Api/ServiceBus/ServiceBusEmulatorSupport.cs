namespace Orders.Api.ServiceBus;

/// <summary>
/// MassTransit v8 has no built-in Azure Service Bus emulator mode (that shipped in v9, a paid
/// release -- MassTransit/MassTransit#5689). Program.cs instead uses the custom-clients
/// Host(uri, ServiceBusClient, ServiceBusAdministrationClient) overload with a client per
/// connection string. Note the emulator does NOT implement the management API: its HTTP port
/// (5300) serves /health only and answers every other path with a generic Atom feed, so the
/// administration client cannot actually query or create entities (verified against
/// GetQueueAsync). Entities must be pre-provisioned via infra/servicebus-config/Config.json,
/// and the send path works without the admin client (verified: order POST -> outbox -> queue).
/// Consume-side receive endpoints are not yet verified. The emulator also enforces a 1-hour
/// ceiling on entity time-to-live/auto-delete, far below MassTransit's defaults (366 days),
/// so any queue MassTransit tries to verify is rejected until these are lowered. Applied once
/// per process; see Program.cs, which only calls this when configuring the emulator connection.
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
