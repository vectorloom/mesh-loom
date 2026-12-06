using Integration.EventBus.Commands;
using MassTransit;
using MassTransit.Testing;
using MeshLoom.Testing.Workers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Workers.Erp.Clients;
using Workers.Erp.Consumers;

namespace Workers.Erp.Tests;

/// <summary>
/// The worker's real registrations (AddErpWorker: typed client, key handler, standard resilience
/// pipeline; SubmitOrderToErpConsumerDefinition: dead-letter alert filter, delayed redelivery,
/// retry, in-memory outbox) on MassTransit's in-memory test harness, with LegacyErp.Adapter
/// replaced by a <see cref="StubApiHandler"/> at the primary-handler level, so every layer above
/// the socket is the production code. Resilience and redelivery settings are shrunk
/// (<see cref="WorkerTestSettings"/>) so failure tests run fast.
/// </summary>
public sealed class WorkerTestHost : IAsyncDisposable
{
    private WorkerTestHost(ServiceProvider provider, StubApiHandler erp, CapturingLoggerProvider logs)
    {
        Provider = provider;
        Harness = provider.GetRequiredService<ITestHarness>();
        Erp = erp;
        Logs = logs;
    }

    public StubApiHandler Erp { get; }

    public CapturingLoggerProvider Logs { get; }

    public ServiceProvider Provider { get; }

    public ITestHarness Harness { get; }

    public static async Task<WorkerTestHost> StartAsync()
    {
        var erp = new StubApiHandler();
        var logs = new CapturingLoggerProvider();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(WorkerTestSettings.Configuration(new Dictionary<string, string?>
            {
                ["LegacyErp:BaseUrl"] = "http://legacy-erp-adapter",
            }))
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging(logging => logging.AddProvider(logs).SetMinimumLevel(LogLevel.Debug));

        services.AddErpWorker(configuration);
        services.AddHttpClient<LegacyErpClient>().ConfigurePrimaryHttpMessageHandler(() => erp);

        services.AddMassTransitTestHarness(x =>
        {
            x.SetTestTimeouts(testTimeout: TimeSpan.FromSeconds(20), testInactivityTimeout: TimeSpan.FromSeconds(1.5));
            x.AddConsumer<SubmitOrderToErpConsumer, SubmitOrderToErpConsumerDefinition>();
        });

        var host = new WorkerTestHost(services.BuildServiceProvider(validateScopes: true), erp, logs);
        await host.Harness.Start();
        return host;
    }

    /// <summary>Sends to erp-queue the way the saga does (CorrelationId = OrderId) and waits until
    /// the bus has gone quiet (all retries and redeliveries done).</summary>
    public async Task DeliverAsync(SubmitOrderToErp command)
    {
        await SendAsync(command);
        await Harness.InactivityTask;
    }

    public async Task SendAsync(SubmitOrderToErp command)
    {
        var endpoint = await Harness.Bus.GetSendEndpoint(new Uri("queue:erp-queue"));
        await endpoint.Send(command, send => send.CorrelationId = command.OrderId);
    }

    public async ValueTask DisposeAsync()
    {
        await Harness.Stop();
        await Provider.DisposeAsync();
    }
}
