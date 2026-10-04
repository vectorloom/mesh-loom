using Integration.EventBus;
using Integration.EventBus.Commands;
using MassTransit;
using MassTransit.Testing;
using MeshLoom.Testing.Workers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Workers.Payment.Clients;
using Workers.Payment.Consumers;

namespace Workers.Payment.Tests;

/// <summary>
/// The worker's real registrations (AddPaymentWorker: typed client, key handler, standard
/// resilience pipeline; both consumer definitions: dead-letter alert filter, delayed redelivery,
/// retry, in-memory outbox) on MassTransit's in-memory test harness, with the gateway and
/// Orders.Api replaced by <see cref="StubApiHandler"/>s at the primary-handler level, so every layer above the socket is
/// the production code. Resilience and redelivery settings are shrunk
/// (<see cref="WorkerTestSettings"/>) so failure tests run fast.
/// </summary>
public sealed class WorkerTestHost : IAsyncDisposable
{
    /// <summary>The token Orders.Api's stub serves for every order unless a test overrides
    /// <see cref="OrdersApi"/>'s response.</summary>
    public const string PaymentMethodToken = "pm_test_visa_4242424242424242";

    private WorkerTestHost(ServiceProvider provider, StubApiHandler paymentGateway, StubApiHandler ordersApi, CapturingLoggerProvider logs)
    {
        Provider = provider;
        Harness = provider.GetRequiredService<ITestHarness>();
        PaymentGateway = paymentGateway;
        OrdersApi = ordersApi;
        Logs = logs;
    }

    public StubApiHandler PaymentGateway { get; }

    /// <summary>Orders.Api, for the just-in-time payment-method fetch (Milestone 4b). By default it
    /// answers every GET .../payment-method with <see cref="PaymentMethodToken"/>.</summary>
    public StubApiHandler OrdersApi { get; }

    public CapturingLoggerProvider Logs { get; }

    public ServiceProvider Provider { get; }

    public ITestHarness Harness { get; }

    /// <param name="configureConsumer">Extra middleware on ChargePaymentConsumer's pipe, added
    /// after the definition's (so innermost, inside the in-memory outbox).</param>
    public static async Task<WorkerTestHost> StartAsync(
        Action<IConsumerConfigurator<ChargePaymentConsumer>>? configureConsumer = null)
    {
        var paymentGateway = new StubApiHandler();
        var ordersApi = new StubApiHandler
        {
            Respond = (request, _, _) =>
            {
                var orderId = Guid.Parse(request.Path.Split('/')[^2]);
                return Task.FromResult(StubApiHandler.Json(System.Net.HttpStatusCode.OK, new Orders.Contracts.PaymentMethodResponse(orderId, PaymentMethodToken)));
            },
        };
        var logs = new CapturingLoggerProvider();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(WorkerTestSettings.Configuration(new Dictionary<string, string?>
            {
                ["PaymentGateway:BaseUrl"] = "http://fake-payment-gateway",
                ["OrdersApi:BaseUrl"] = "http://orders-api",
            }))
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging(logging => logging.AddProvider(logs).SetMinimumLevel(LogLevel.Debug));

        services.AddPaymentWorker(configuration);
        services.AddHttpClient<PaymentGatewayClient>().ConfigurePrimaryHttpMessageHandler(() => paymentGateway);
        services.AddHttpClient<OrdersApiClient>().ConfigurePrimaryHttpMessageHandler(() => ordersApi);

        services.AddMassTransitTestHarness(x =>
        {
            x.SetTestTimeouts(testTimeout: TimeSpan.FromSeconds(20), testInactivityTimeout: TimeSpan.FromSeconds(1.5));
            x.AddConsumer<ChargePaymentConsumer, ChargePaymentConsumerDefinition>(consumer => configureConsumer?.Invoke(consumer));
            x.AddConsumer<RefundPaymentConsumer, RefundPaymentConsumerDefinition>();
        });

        var host = new WorkerTestHost(services.BuildServiceProvider(validateScopes: true), paymentGateway, ordersApi, logs);
        await host.Harness.Start();
        return host;
    }

    /// <summary>Sends to payment-queue the way the saga does (CorrelationId = OrderId) and waits
    /// until the bus has gone quiet (all retries, redeliveries and replies done).</summary>
    public async Task DeliverAsync<T>(T command)
        where T : class, IIntegrationCommand
    {
        await SendAsync(command);
        await Harness.InactivityTask;
    }

    public async Task SendAsync<T>(T command)
        where T : class, IIntegrationCommand
    {
        var endpoint = await Harness.Bus.GetSendEndpoint(new Uri("queue:payment-queue"));
        await endpoint.Send(command, send => send.CorrelationId = OrderIdOf(command));
    }

    public async ValueTask DisposeAsync()
    {
        await Harness.Stop();
        await Provider.DisposeAsync();
    }

    private static Guid OrderIdOf(IIntegrationCommand command) => command switch
    {
        ChargePayment charge => charge.OrderId,
        RefundPayment refund => refund.OrderId,
        _ => throw new ArgumentException($"Unexpected command {command.GetType().Name}."),
    };
}
