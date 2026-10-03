using Integration.EventBus;
using Integration.EventBus.Commands;
using MassTransit;
using MassTransit.Testing;
using MeshLoom.Testing.Workers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Workers.Inventory.Clients;
using Workers.Inventory.Consumers;

namespace Workers.Inventory.Tests;

/// <summary>
/// The worker's real registrations (AddInventoryWorker: typed client, key handler, standard
/// resilience pipeline; both consumer definitions: dead-letter alert filter, delayed redelivery,
/// retry, in-memory outbox) on MassTransit's in-memory test harness, with Inventory.Api replaced
/// by a <see cref="StubApiHandler"/> at the primary-handler level, so every layer above the socket
/// is the production code. Resilience and redelivery settings are shrunk
/// (<see cref="WorkerTestSettings"/>) so failure tests run fast.
/// </summary>
public sealed class WorkerTestHost : IAsyncDisposable
{
    private WorkerTestHost(ServiceProvider provider, StubApiHandler inventoryApi, CapturingLoggerProvider logs)
    {
        Provider = provider;
        Harness = provider.GetRequiredService<ITestHarness>();
        InventoryApi = inventoryApi;
        Logs = logs;
    }

    public StubApiHandler InventoryApi { get; }

    public CapturingLoggerProvider Logs { get; }

    public ServiceProvider Provider { get; }

    public ITestHarness Harness { get; }

    /// <param name="configureReserve">Extra middleware on ReserveInventoryConsumer's pipe, added
    /// after the definition's (so innermost, inside the in-memory outbox).</param>
    public static async Task<WorkerTestHost> StartAsync(
        Action<IConsumerConfigurator<ReserveInventoryConsumer>>? configureReserve = null)
    {
        var inventoryApi = new StubApiHandler();
        var logs = new CapturingLoggerProvider();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(WorkerTestSettings.Configuration(new Dictionary<string, string?>
            {
                ["InventoryApi:BaseUrl"] = "http://inventory-api",
            }))
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging(logging => logging.AddProvider(logs).SetMinimumLevel(LogLevel.Debug));

        services.AddInventoryWorker(configuration);
        services.AddHttpClient<InventoryApiClient>().ConfigurePrimaryHttpMessageHandler(() => inventoryApi);

        services.AddMassTransitTestHarness(x =>
        {
            x.SetTestTimeouts(testTimeout: TimeSpan.FromSeconds(20), testInactivityTimeout: TimeSpan.FromSeconds(1.5));
            x.AddConsumer<ReserveInventoryConsumer, ReserveInventoryConsumerDefinition>(consumer => configureReserve?.Invoke(consumer));
            x.AddConsumer<ReleaseInventoryConsumer, ReleaseInventoryConsumerDefinition>();
        });

        var host = new WorkerTestHost(services.BuildServiceProvider(validateScopes: true), inventoryApi, logs);
        await host.Harness.Start();
        return host;
    }

    /// <summary>Sends to inventory-queue the way the saga does (CorrelationId = OrderId) and waits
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
        var endpoint = await Harness.Bus.GetSendEndpoint(new Uri("queue:inventory-queue"));
        await endpoint.Send(command, send => send.CorrelationId = OrderIdOf(command));
    }

    public async ValueTask DisposeAsync()
    {
        await Harness.Stop();
        await Provider.DisposeAsync();
    }

    private static Guid OrderIdOf(IIntegrationCommand command) => command switch
    {
        ReserveInventory reserve => reserve.OrderId,
        ReleaseInventory release => release.OrderId,
        _ => throw new ArgumentException($"Unexpected command {command.GetType().Name}."),
    };
}
