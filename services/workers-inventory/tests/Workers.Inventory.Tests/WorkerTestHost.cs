using MassTransit;
using MassTransit.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Workers.Inventory.Clients;
using Workers.Inventory.Consumers;

namespace Workers.Inventory.Tests;

/// <summary>
/// The worker's real registrations (AddInventoryWorker: typed clients, key handler, standard
/// resilience pipeline; OrderPlacedConsumerDefinition: dead-letter alert filter, delayed
/// redelivery, retry, in-memory outbox) on MassTransit's in-memory test harness, with the two APIs replaced by
/// <see cref="StubApiHandler"/>s at the primary-handler level, so every layer above the socket
/// is the production code. Resilience settings and delayed-redelivery intervals are shrunk (300 ms
/// attempt timeout, 10 ms retry delay, 100 ms redeliveries) so failure tests run fast; the circuit breaker's minimum throughput is set high enough
/// that it never opens mid-test.
/// </summary>
public sealed class WorkerTestHost : IAsyncDisposable
{
    public const string ApiKey = "worker-tests-internal-key";
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromMilliseconds(300);
    public const int HttpMaxRetryAttempts = 3;

    /// <summary>Delayed redelivery shrunk from 30 s/2 min/5 min to milliseconds, same count.</summary>
    public static readonly TimeSpan[] DelayedRedeliveryIntervals =
        [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100)];

    private WorkerTestHost(ServiceProvider provider, StubApiHandler inventoryApi, StubApiHandler ordersApi, CapturingLoggerProvider logs)
    {
        Provider = provider;
        Harness = provider.GetRequiredService<ITestHarness>();
        InventoryApi = inventoryApi;
        OrdersApi = ordersApi;
        Logs = logs;
    }

    public StubApiHandler InventoryApi { get; }

    public StubApiHandler OrdersApi { get; }

    public CapturingLoggerProvider Logs { get; }

    public ServiceProvider Provider { get; }

    public ITestHarness Harness { get; }

    /// <param name="configureConsumer">Extra middleware on the consumer's pipe, added after the
    /// definition's (so innermost, inside the in-memory outbox).</param>
    public static async Task<WorkerTestHost> StartAsync(
        Action<IConsumerConfigurator<OrderPlacedConsumer>>? configureConsumer = null)
    {
        var inventoryApi = new StubApiHandler();
        var ordersApi = new StubApiHandler();
        var logs = new CapturingLoggerProvider();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["InventoryApi:BaseUrl"] = "http://inventory-api",
                ["OrdersApi:BaseUrl"] = "http://orders-api",
                ["InternalAuth:ApiKey"] = ApiKey,
                ["DownstreamHttp:Resilience:AttemptTimeout:Timeout"] = AttemptTimeout.ToString("c"),
                ["DownstreamHttp:Resilience:TotalRequestTimeout:Timeout"] = "00:00:10",
                ["DownstreamHttp:Resilience:Retry:MaxRetryAttempts"] = HttpMaxRetryAttempts.ToString(),
                ["DownstreamHttp:Resilience:Retry:BackoffType"] = "Constant",
                ["DownstreamHttp:Resilience:Retry:UseJitter"] = "false",
                ["DownstreamHttp:Resilience:Retry:Delay"] = "00:00:00.010",
                ["DownstreamHttp:Resilience:CircuitBreaker:SamplingDuration"] = "00:00:01",
                ["DownstreamHttp:Resilience:CircuitBreaker:MinimumThroughput"] = "1000",
                ["Worker:DelayedRedeliveryIntervals:0"] = DelayedRedeliveryIntervals[0].ToString("c"),
                ["Worker:DelayedRedeliveryIntervals:1"] = DelayedRedeliveryIntervals[1].ToString("c"),
                ["Worker:DelayedRedeliveryIntervals:2"] = DelayedRedeliveryIntervals[2].ToString("c"),
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging(logging => logging.AddProvider(logs).SetMinimumLevel(LogLevel.Debug));

        services.AddInventoryWorker(configuration);
        services.AddHttpClient<InventoryApiClient>().ConfigurePrimaryHttpMessageHandler(() => inventoryApi);
        services.AddHttpClient<OrdersApiClient>().ConfigurePrimaryHttpMessageHandler(() => ordersApi);

        services.AddMassTransitTestHarness(x =>
        {
            x.SetTestTimeouts(testTimeout: TimeSpan.FromSeconds(20), testInactivityTimeout: TimeSpan.FromSeconds(1.5));
            x.AddConsumer<OrderPlacedConsumer, OrderPlacedConsumerDefinition>(consumer => configureConsumer?.Invoke(consumer));
        });

        var host = new WorkerTestHost(services.BuildServiceProvider(validateScopes: true), inventoryApi, ordersApi, logs);
        await host.Harness.Start();
        return host;
    }

    /// <summary>Publishes and waits until the bus has gone quiet (all retries/sends done).</summary>
    public async Task DeliverAsync(object message)
    {
        await Harness.Bus.Publish(message);
        await Harness.InactivityTask;
    }

    public async ValueTask DisposeAsync()
    {
        await Harness.Stop();
        await Provider.DisposeAsync();
    }
}
