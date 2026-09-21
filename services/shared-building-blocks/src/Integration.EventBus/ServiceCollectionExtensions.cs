using Integration.EventBus.EventGrid;
using Integration.EventBus.ServiceBus;
using Microsoft.Extensions.DependencyInjection;

namespace Integration.EventBus;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers CompositeIntegrationEventBus as IIntegrationEventBus, plus its two transport
    /// legs and the default Service Bus routing table. The caller is still responsible for
    /// registering MassTransit itself (for ISendEndpointProvider) and an IEventGridOutboxWriter
    /// implementation backed by its own DbContext — this only wires the parts Integration.EventBus
    /// owns, per the same reasoning IEventGridOutboxWriter documents.
    /// </summary>
    public static IServiceCollection AddIntegrationEventBus(this IServiceCollection services)
    {
        services.AddSingleton<IServiceBusEventRouter, DefaultServiceBusEventRouter>();
        services.AddScoped<ServiceBusIntegrationEventBus>();
        services.AddScoped<EventGridIntegrationEventBus>();
        services.AddScoped<IIntegrationEventBus, CompositeIntegrationEventBus>();
        return services;
    }
}
