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
/// redelivery, retry, in-memory outbox) on MassTransit's in-memory test harness, with Shipping.Api
/// and FakeShippingCarrier replaced by <see cref="StubApiHandler"/>s at the
/// primary-handler level, so every layer above the socket is the production code. Resilience and
/// redelivery settings are shrunk (<see cref="WorkerTestSettings"/>) so failure tests run fast.
/// </summary>
public sealed class WorkerTestHost : IAsyncDisposable
{
    private WorkerTestHost(
        ServiceProvider provider,
        StubApiHandler shippingApi,
        StubApiHandler carrier,
        CapturingLoggerProvider logs)
    {
        Provider = provider;
        Harness = provider.GetRequiredService<ITestHarness>();
        ShippingApi = shippingApi;
        Carrier = carrier;
        Logs = logs;
    }

    public StubApiHandler ShippingApi { get; }

    public StubApiHandler Carrier { get; }

    public CapturingLoggerProvider Logs { get; }

    public ServiceProvider Provider { get; }

    public ITestHarness Harness { get; }

    public static async Task<WorkerTestHost> StartAsync()
    {
        var shippingApi = new StubApiHandler();
        var carrier = new StubApiHandler();
        var logs = new CapturingLoggerProvider();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(WorkerTestSettings.Configuration(new Dictionary<string, string?>
            {
                ["ShippingApi:BaseUrl"] = "http://shipping-api",
                ["ShippingCarrier:BaseUrl"] = "http://fake-shipping-carrier",
            }))
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging(logging => logging.AddProvider(logs).SetMinimumLevel(LogLevel.Debug));

        services.AddShippingWorker(configuration);
        services.AddHttpClient<ShippingApiClient>().ConfigurePrimaryHttpMessageHandler(() => shippingApi);
        services.AddHttpClient<ShippingCarrierClient>().ConfigurePrimaryHttpMessageHandler(() => carrier);

        services.AddMassTransitTestHarness(x =>
        {
            x.SetTestTimeouts(testTimeout: TimeSpan.FromSeconds(20), testInactivityTimeout: TimeSpan.FromSeconds(1.5));
            x.AddConsumer<ArrangeShipmentConsumer, ArrangeShipmentConsumerDefinition>();
            x.AddConsumer<CancelShipmentConsumer, CancelShipmentConsumerDefinition>();
        });

        var host = new WorkerTestHost(services.BuildServiceProvider(validateScopes: true), shippingApi, carrier, logs);
        await host.Harness.Start();
        return host;
    }

    /// <summary>Sends to shipping-queue the way the saga does (CorrelationId = OrderId) and waits
    /// until the bus has gone quiet (all retries, redeliveries and replies done).</summary>
    public async Task DeliverAsync<T>(T command)
        where T : class, Integration.EventBus.IIntegrationCommand
    {
        await SendAsync(command);
        await Harness.InactivityTask;
    }

    public async Task SendAsync<T>(T command)
        where T : class, Integration.EventBus.IIntegrationCommand
    {
        var orderId = command switch
        {
            Integration.EventBus.Commands.ArrangeShipment arrange => arrange.OrderId,
            Integration.EventBus.Commands.CancelShipment cancel => cancel.OrderId,
            _ => throw new ArgumentException($"Unexpected command {command.GetType().Name}."),
        };
        var endpoint = await Harness.Bus.GetSendEndpoint(new Uri("queue:shipping-queue"));
        await endpoint.Send(command, send => send.CorrelationId = orderId);
    }

    public async ValueTask DisposeAsync()
    {
        await Harness.Stop();
        await Provider.DisposeAsync();
    }
}
