using BuildingBlocks.Messaging.Workers;
using Workers.Payment.Clients;

namespace Workers.Payment;

public static class WorkerServiceCollectionExtensions
{
    public const string PaymentGatewayBaseUrlKey = "PaymentGateway:BaseUrl";

    /// <summary>
    /// Everything the consumers need except MassTransit itself: WorkerOptions and the typed gateway
    /// client (key handler and explicit resilience settings, see
    /// <see cref="DownstreamHttpExtensions.AddDownstreamApiClient{TClient}"/>). Shared by
    /// Program.cs and the tests. No Orders.Api client since Milestone 4: the saga owns the
    /// order's status.
    /// </summary>
    public static IServiceCollection AddPaymentWorker(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<WorkerOptions>()
            .Bind(configuration.GetSection(WorkerOptions.SectionName))
            .Validate(o => o.MaxDeliveryCount > 0, "Worker:MaxDeliveryCount must be positive.");

        services.AddDownstreamApiClient<PaymentGatewayClient>(PaymentGatewayBaseUrlKey, configuration);

        return services;
    }

    /// <summary>Readiness check for the gateway (its /health liveness endpoint).</summary>
    public static IHealthChecksBuilder AddDownstreamApiChecks(this IHealthChecksBuilder builder, IEnumerable<string> tags) =>
        builder.AddDownstreamApiCheck("fake-payment-gateway", PaymentGatewayBaseUrlKey, tags);
}
