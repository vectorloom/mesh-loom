using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;

namespace BuildingBlocks.Messaging;

public static class ServiceBusBusConfiguratorExtensions
{
    /// <summary>
    /// The Host/emulator part of a UsingAzureServiceBus callback: lowers MassTransit's entity
    /// defaults for the emulator (<see cref="ServiceBusEmulatorSupport"/>) and points the bus at
    /// the clients <see cref="ServiceBusServiceCollectionExtensions.AddServiceBusClients"/>
    /// registered. Receive endpoints, outbox and consumer wiring stay with the caller.
    /// </summary>
    public static void UseServiceBusEmulatorHost(this IServiceBusBusFactoryConfigurator cfg, IBusRegistrationContext context)
    {
        ServiceBusEmulatorSupport.LowerEntityDefaultsForEmulator();

        var serviceBusClient = context.GetRequiredService<ServiceBusClient>();
        var adminClient = context.GetRequiredService<ServiceBusAdministrationClient>();

        // hostAddress is just MassTransit's logical namespace identifier here, not a network
        // target -- both clients above already carry the real connection details.
        cfg.Host(new Uri("sb://servicebus-emulator"), serviceBusClient, adminClient);
    }
}
