using BuildingBlocks.Messaging.Workers;
using Workers.Payment.Clients;

namespace Workers.Payment;

public static class WorkerServiceCollectionExtensions
{
    public const string PaymentGatewayBaseUrlKey = "PaymentGateway:BaseUrl";
    public const string OrdersApiBaseUrlKey = "OrdersApi:BaseUrl";

    /// <summary>
    /// Everything the consumers need except MassTransit itself: WorkerOptions and the typed gateway
    /// and Orders.Api clients (key handler and explicit resilience settings, see
    /// <see cref="DownstreamHttpExtensions.AddDownstreamApiClient{TClient}"/>). Shared by
    /// Program.cs and the tests. The Orders.Api client only reads the payment method (Milestone
    /// 4b); the saga owns the order's status.
    /// </summary>
    public static IServiceCollection AddPaymentWorker(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<WorkerOptions>()
            .Bind(configuration.GetSection(WorkerOptions.SectionName))
            .Validate(o => o.MaxDeliveryCount > 0, "Worker:MaxDeliveryCount must be positive.");

        services.AddDownstreamApiClient<PaymentGatewayClient>(PaymentGatewayBaseUrlKey, configuration);
        services.AddDownstreamApiClient<OrdersApiClient>(OrdersApiBaseUrlKey, configuration);

        return services;
    }

    /// <summary>Readiness checks for the gateway and Orders.Api (their /health liveness endpoints).</summary>
    public static IHealthChecksBuilder AddDownstreamApiChecks(this IHealthChecksBuilder builder, IEnumerable<string> tags) =>
        builder
            .AddDownstreamApiCheck("fake-payment-gateway", PaymentGatewayBaseUrlKey, tags)
            .AddDownstreamApiCheck("orders-api", OrdersApiBaseUrlKey, tags);
}
