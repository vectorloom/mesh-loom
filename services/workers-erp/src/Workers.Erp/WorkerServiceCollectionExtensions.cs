using BuildingBlocks.Messaging.Workers;
using Workers.Erp.Clients;

namespace Workers.Erp;

public static class WorkerServiceCollectionExtensions
{
    public const string LegacyErpBaseUrlKey = "LegacyErp:BaseUrl";

    /// <summary>
    /// Everything SubmitOrderToErpConsumer needs except MassTransit itself: WorkerOptions and the
    /// typed LegacyErp.Adapter client (internal key on, explicit resilience settings from
    /// DownstreamHttp:Resilience, see <see cref="DownstreamHttpExtensions.AddDownstreamApiClient{TClient}"/>).
    /// Retrying the POST is safe: the adapter is idempotent by ORDR_ID. Shared by Program.cs and
    /// the tests.
    /// </summary>
    public static IServiceCollection AddErpWorker(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<WorkerOptions>()
            .Bind(configuration.GetSection(WorkerOptions.SectionName))
            .Validate(o => o.MaxDeliveryCount > 0, "Worker:MaxDeliveryCount must be positive.");

        services.AddDownstreamApiClient<LegacyErpClient>(LegacyErpBaseUrlKey, configuration);

        return services;
    }

    /// <summary>Readiness check for LegacyErp.Adapter (its /health liveness endpoint).</summary>
    public static IHealthChecksBuilder AddDownstreamApiChecks(this IHealthChecksBuilder builder, IEnumerable<string> tags) =>
        builder.AddDownstreamApiCheck("legacy-erp-adapter", LegacyErpBaseUrlKey, tags);
}
