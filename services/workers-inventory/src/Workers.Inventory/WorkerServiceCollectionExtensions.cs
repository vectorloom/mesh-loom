using BuildingBlocks.Messaging.Workers;
using Workers.Inventory.Clients;

namespace Workers.Inventory;

public static class WorkerServiceCollectionExtensions
{
    public const string InventoryApiBaseUrlKey = "InventoryApi:BaseUrl";
    public const string OrdersApiBaseUrlKey = "OrdersApi:BaseUrl";

    /// <summary>
    /// Everything OrderPlacedConsumer needs except MassTransit itself: WorkerOptions and the two
    /// typed HttpClients (key handler and explicit resilience settings, see
    /// <see cref="DownstreamHttpExtensions.AddDownstreamApiClient{TClient}"/>). Shared by
    /// Program.cs and the tests.
    /// </summary>
    public static IServiceCollection AddInventoryWorker(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<WorkerOptions>()
            .Bind(configuration.GetSection(WorkerOptions.SectionName))
            .Validate(o => o.MaxDeliveryCount > 0, "Worker:MaxDeliveryCount must be positive.");

        services.AddDownstreamApiClient<InventoryApiClient>(InventoryApiBaseUrlKey, configuration);
        services.AddDownstreamApiClient<OrdersApiClient>(OrdersApiBaseUrlKey, configuration);

        return services;
    }

    /// <summary>Readiness checks for both downstream APIs (their /health liveness endpoints).</summary>
    public static IHealthChecksBuilder AddDownstreamApiChecks(this IHealthChecksBuilder builder, IEnumerable<string> tags) =>
        builder
            .AddDownstreamApiCheck("inventory-api", InventoryApiBaseUrlKey, tags)
            .AddDownstreamApiCheck("orders-api", OrdersApiBaseUrlKey, tags);
}
