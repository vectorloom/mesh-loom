using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BuildingBlocks.Messaging;

public static class ServiceBusServiceCollectionExtensions
{
    public const string ConnectionStringKey = "ServiceBus:ConnectionString";

    public const string AdminConnectionStringKey = "ServiceBus:AdminConnectionString";

    /// <summary>
    /// Registers the ServiceBusClient and ServiceBusAdministrationClient singletons from
    /// ServiceBus:ConnectionString / ServiceBus:AdminConnectionString (both required). Shared by
    /// the MassTransit bus (<see cref="ServiceBusBusConfiguratorExtensions.UseServiceBusEmulatorHost"/>)
    /// and <see cref="ServiceBusHealthCheck"/>. Deliberately does not call AddMassTransit: the
    /// caller owns that, since Orders.Api adds its EF Core outbox inside it and workers register
    /// consumers.
    /// </summary>
    /// <remarks>
    /// The connection strings are read from the container's IConfiguration when the clients are
    /// first resolved, not from builder.Configuration at registration time. With minimal hosting,
    /// WebApplicationFactory's ConfigureAppConfiguration overrides are only applied at Build(),
    /// so an eager read would silently keep appsettings.json's docker-compose hostnames in
    /// integration tests. The bus resolves both clients as it starts, so a missing setting still
    /// fails at startup.
    /// </remarks>
    public static IServiceCollection AddServiceBusClients(this IServiceCollection services)
    {
        services.AddSingleton(sp => new ServiceBusClient(GetRequired(sp, ConnectionStringKey)));
        services.AddSingleton(sp => new ServiceBusAdministrationClient(GetRequired(sp, AdminConnectionStringKey)));
        return services;
    }

    private static string GetRequired(IServiceProvider sp, string key) =>
        sp.GetRequiredService<IConfiguration>()[key]
        ?? throw new InvalidOperationException($"{key} is not configured.");
}
