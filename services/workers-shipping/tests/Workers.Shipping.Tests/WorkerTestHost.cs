using MassTransit;
using MassTransit.Testing;
using MeshLoom.Testing.Workers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Workers.Shipping.Clients;
using Workers.Shipping.Consumers;

namespace Workers.Shipping.Tests;

/// <summary>
/// The worker's real registrations (AddShippingWorker: typed clients, key handler, standard
/// resilience pipeline; ArrangeShipmentConsumerDefinition: dead-letter alert filter, delayed
/// redelivery, retry, in-memory outbox) on MassTransit's in-memory test harness, with Shipping.Api,
/// FakeShippingCarrier and Orders.Api replaced by <see cref="StubApiHandler"/>s at the
/// primary-handler level, so every layer above the socket is the production code. Resilience and
/// redelivery settings are shrunk (<see cref="WorkerTestSettings"/>) so failure tests run fast.
/// </summary>
public sealed class WorkerTestHost : IAsyncDisposable
{
    private WorkerTestHost(
        ServiceProvider provider,
        StubApiHandler shippingApi,
        StubApiHandler carrier,
        StubApiHandler ordersApi,
        CapturingLoggerProvider logs)
    {
        Provider = provider;
        Harness = provider.GetRequiredService<ITestHarness>();
        ShippingApi = shippingApi;
        Carrier = carrier;
        OrdersApi = ordersApi;
        Logs = logs;
    }

    public StubApiHandler ShippingApi { get; }

    public StubApiHandler Carrier { get; }

    public StubApiHandler OrdersApi { get; }

    public CapturingLoggerProvider Logs { get; }

    public ServiceProvider Provider { get; }

    public ITestHarness Harness { get; }

    public static async Task<WorkerTestHost> StartAsync()
    {
        var shippingApi = new StubApiHandler();
        var carrier = new StubApiHandler();
        var ordersApi = new StubApiHandler();
        var logs = new CapturingLoggerProvider();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(WorkerTestSettings.Configuration(new Dictionary<string, string?>
            {
                ["ShippingApi:BaseUrl"] = "http://shipping-api",
                ["ShippingCarrier:BaseUrl"] = "http://fake-shipping-carrier",
                ["OrdersApi:BaseUrl"] = "http://orders-api",
            }))
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging(logging => logging.AddProvider(logs).SetMinimumLevel(LogLevel.Debug));

        services.AddShippingWorker(configuration);
        services.AddHttpClient<ShippingApiClient>().ConfigurePrimaryHttpMessageHandler(() => shippingApi);
        services.AddHttpClient<ShippingCarrierClient>().ConfigurePrimaryHttpMessageHandler(() => carrier);
        services.AddHttpClient<OrdersApiClient>().ConfigurePrimaryHttpMessageHandler(() => ordersApi);

        services.AddMassTransitTestHarness(x =>
        {
            x.SetTestTimeouts(testTimeout: TimeSpan.FromSeconds(20), testInactivityTimeout: TimeSpan.FromSeconds(1.5));
            x.AddConsumer<ArrangeShipmentConsumer, ArrangeShipmentConsumerDefinition>();
        });

        var host = new WorkerTestHost(services.BuildServiceProvider(validateScopes: true), shippingApi, carrier, ordersApi, logs);
        await host.Harness.Start();
        return host;
    }

    /// <summary>Sends to shipping-queue the way Workers.Payment does (CorrelationId = OrderId)
    /// and waits until the bus has gone quiet (all retries and redeliveries done).</summary>
    public async Task DeliverAsync(Integration.EventBus.Commands.ArrangeShipment command)
    {
        await SendAsync(command);
        await Harness.InactivityTask;
    }

    public async Task SendAsync(Integration.EventBus.Commands.ArrangeShipment command)
    {
        var endpoint = await Harness.Bus.GetSendEndpoint(new Uri("queue:shipping-queue"));
        await endpoint.Send(command, send => send.CorrelationId = command.OrderId);
    }

    public async ValueTask DisposeAsync()
    {
        await Harness.Stop();
        await Provider.DisposeAsync();
    }
}
