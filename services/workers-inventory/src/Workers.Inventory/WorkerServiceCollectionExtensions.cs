using BuildingBlocks.ServiceAuth;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Workers.Inventory.Clients;
using Workers.Inventory.Health;

namespace Workers.Inventory;

public static class WorkerServiceCollectionExtensions
{
    public const string InventoryApiBaseUrlKey = "InventoryApi:BaseUrl";
    public const string OrdersApiBaseUrlKey = "OrdersApi:BaseUrl";
    public const string ResilienceSectionKey = "DownstreamHttp:Resilience";

    /// <summary>
    /// Everything OrderPlacedConsumer needs except MassTransit itself: WorkerOptions and the two
    /// typed HttpClients. Each client stamps X-Internal-Api-Key (InternalAuth:ApiKey) on every
    /// attempt and runs Microsoft.Extensions.Http.Resilience's standard pipeline (rate limiter,
    /// total timeout, retry, circuit breaker, per-attempt timeout). Its timeouts, retry and
    /// breaker settings come from DownstreamHttp:Resilience in configuration, set explicitly in
    /// appsettings.json rather than left at library defaults. Shared by Program.cs and the tests.
    /// Base URLs are read when a client is created, so test configuration overrides apply.
    /// </summary>
    public static IServiceCollection AddInventoryWorker(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<WorkerOptions>()
            .Bind(configuration.GetSection(WorkerOptions.SectionName))
            .Validate(o => o.MaxDeliveryCount > 0, "Worker:MaxDeliveryCount must be positive.");

        var resilience = configuration.GetSection(ResilienceSectionKey);

        ConfigureDownstreamClient(
            services.AddHttpClient<InventoryApiClient>((sp, client) => client.BaseAddress = BaseUri(sp, InventoryApiBaseUrlKey)),
            resilience);
        ConfigureDownstreamClient(
            services.AddHttpClient<OrdersApiClient>((sp, client) => client.BaseAddress = BaseUri(sp, OrdersApiBaseUrlKey)),
            resilience);

        services.AddHttpClient(DownstreamApiHealthCheck.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(5));

        return services;
    }

    // Handler order = registration order, outermost first: the resilience pipeline wraps the key
    // handler, so every retry attempt is a fresh request that gets the header stamped again.
    private static void ConfigureDownstreamClient(IHttpClientBuilder client, IConfigurationSection resilience)
    {
        client.AddStandardResilienceHandler(resilience);
        client.AddInternalApiKeyHandler();
    }

    /// <summary>Readiness checks for both downstream APIs (their /health liveness endpoints).</summary>
    public static IHealthChecksBuilder AddDownstreamApiChecks(this IHealthChecksBuilder builder, IEnumerable<string> tags) =>
        builder
            .Add(DownstreamRegistration("inventory-api", InventoryApiBaseUrlKey, tags))
            .Add(DownstreamRegistration("orders-api", OrdersApiBaseUrlKey, tags));

    private static HealthCheckRegistration DownstreamRegistration(string name, string baseUrlKey, IEnumerable<string> tags) =>
        new(
            name,
            sp => new DownstreamApiHealthCheck(
                sp.GetRequiredService<IHttpClientFactory>(),
                new Uri(BaseUri(sp, baseUrlKey), "health")),
            failureStatus: null,
            tags);

    private static Uri BaseUri(IServiceProvider sp, string key)
    {
        var value = sp.GetRequiredService<IConfiguration>()[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{key} is not configured.");
        }

        // A trailing slash makes the clients' relative paths ("v1/...") resolve under it.
        return new Uri(value.TrimEnd('/') + "/");
    }
}
