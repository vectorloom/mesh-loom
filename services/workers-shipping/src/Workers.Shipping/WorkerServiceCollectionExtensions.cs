using BuildingBlocks.Messaging.Workers;
using Workers.Shipping.Clients;

namespace Workers.Shipping;

public static class WorkerServiceCollectionExtensions
{
    public const string ShippingApiBaseUrlKey = "ShippingApi:BaseUrl";
    public const string ShippingCarrierBaseUrlKey = "ShippingCarrier:BaseUrl";
    public const string OrdersApiBaseUrlKey = "OrdersApi:BaseUrl";

    /// <summary>
    /// Everything ArrangeShipmentConsumer needs except MassTransit itself: WorkerOptions and the
    /// three typed HttpClients (key handler and explicit resilience settings, see
    /// <see cref="DownstreamHttpExtensions.AddDownstreamApiClient{TClient}"/>). Shared by
    /// Program.cs and the tests.
    /// </summary>
    public static IServiceCollection AddShippingWorker(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<WorkerOptions>()
            .Bind(configuration.GetSection(WorkerOptions.SectionName))
            .Validate(o => o.MaxDeliveryCount > 0, "Worker:MaxDeliveryCount must be positive.");

        services.AddDownstreamApiClient<ShippingApiClient>(ShippingApiBaseUrlKey, configuration);
        services.AddDownstreamApiClient<ShippingCarrierClient>(ShippingCarrierBaseUrlKey, configuration);
        services.AddDownstreamApiClient<OrdersApiClient>(OrdersApiBaseUrlKey, configuration);

        return services;
    }

    /// <summary>Readiness checks for the three downstream APIs (their /health liveness endpoints).</summary>
    public static IHealthChecksBuilder AddDownstreamApiChecks(this IHealthChecksBuilder builder, IEnumerable<string> tags) =>
        builder
            .AddDownstreamApiCheck("shipping-api", ShippingApiBaseUrlKey, tags)
            .AddDownstreamApiCheck("fake-shipping-carrier", ShippingCarrierBaseUrlKey, tags)
            .AddDownstreamApiCheck("orders-api", OrdersApiBaseUrlKey, tags);
}
