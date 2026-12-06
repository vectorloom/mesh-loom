using System.Net.Http.Json;
using Azure.Messaging.ServiceBus;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using MeshLoom.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orders.Api.Pricing;
using Orders.Infrastructure;
using Serilog.Core;
using Testcontainers.MsSql;
using Testcontainers.ServiceBus;

namespace Orders.Api.Tests;

/// <summary>
/// Boots real infrastructure for the whole test collection -- SQL Server, the Service Bus
/// emulator (Testcontainers.ServiceBus, reusing the same Config.json docker-compose provisions),
/// and the Event Grid emulator (a generic container, since no Testcontainers module exists for
/// it) -- and hosts Orders.Api against all three via WebApplicationFactory, per
/// docs/coding-standards.md ("Api.Tests for integration tests -- WebApplicationFactory&lt;Program&gt;
/// + Testcontainers"). The order-events namespace topic has the compose topology: a pull
/// subscription (notifications) and a push subscription to a TestWebhookReceiver standing in for
/// docker-compose's analytics-sink container, so tests can assert exactly what Event Grid
/// delivered on both.
/// </summary>
public class OrdersApiFixture : WebApplicationFactory<Program>, IAsyncLifetime
{
    private const string ServiceBusDbAlias = "servicebus-db";
    private const string ServiceBusDbPassword = "Test-only-Sb-Emulator-Db-1";

    private readonly MsSqlContainer _sqlContainer = new MsSqlBuilder(TestImages.MsSql).Build();

    // The emulator's own backing database is supplied explicitly (rather than left to
    // ServiceBusBuilder's default) so it is pinned to the same image as docker-compose's
    // servicebus-emulator-db.
    private readonly INetwork _serviceBusNetwork;
    private readonly MsSqlContainer _serviceBusDbContainer;
    private readonly ServiceBusContainer _serviceBusContainer;

    public OrdersApiFixture()
    {
        _serviceBusNetwork = new NetworkBuilder().Build();
        _serviceBusDbContainer = new MsSqlBuilder(TestImages.MsSql)
            .WithPassword(ServiceBusDbPassword)
            .WithNetwork(_serviceBusNetwork)
            .WithNetworkAliases(ServiceBusDbAlias)
            .Build();
        _serviceBusContainer = new ServiceBusBuilder(TestImages.ServiceBusEmulator)
            .WithAcceptLicenseAgreement(true)
            .WithMsSqlContainer(_serviceBusNetwork, _serviceBusDbContainer, ServiceBusDbAlias, ServiceBusDbPassword)
            .WithConfig(Path.Combine(AppContext.BaseDirectory, "servicebus-config", "Config.json"))
            .Build();
    }

    /// <summary>Test-only value for InternalAuth:ApiKey (the real one comes from user-secrets or
    /// infra/.env and is never committed).</summary>
    public const string InternalApiKey = "orders-api-tests-internal-key";

    /// <summary>The partner client and the Storefront's client (Milestone 5). Their secrets and the
    /// token signing key are generated per test run: since Milestone 5 nothing is committed.</summary>
    public const string PartnerClientId = "partner-storefront";

    public const string StorefrontClientId = "storefront-web";

    /// <summary>Milestone 6b: a second partner, for the per-client ownership tests (generated
    /// secret, like the others).</summary>
    public const string OtherPartnerClientId = "partner-other";

    public static readonly string OtherPartnerClientSecret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));

    public static readonly string PartnerClientSecret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));

    public static readonly string StorefrontClientSecret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));

    /// <summary>Generated per run. Exposed so a test can mint a token PartnerTokenService never
    /// would (for example one without a client_id).</summary>
    public static readonly string SigningKey = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    private IContainer _eventGridContainer = null!;
    private string _eventGridConfigPath = null!;

    public TestWebhookReceiver WebhookReceiver { get; private set; } = null!;

    /// <summary>Milestone 6b: Inventory.Api's product reads, which Orders.Api prices every order
    /// from. Register a test's products here (<see cref="FakeInventoryApi.Line"/>).</summary>
    public FakeInventoryApi Inventory { get; } = new();

    /// <summary>Milestone 7: every Serilog event the host writes (the FraudCheck flag's log lines).</summary>
    public LogEventCapture Logs { get; } = new();

    /// <summary>Milestone 7c: a command interceptor on the host's OrdersDbContext, inert unless a
    /// test arms it (the forced deadlock; counting a statement's failed attempts).</summary>
    public SqlCommandHooks SqlCommands { get; } = new();

    /// <summary>The namespace topic Orders.Api publishes to, with the same two subscriptions as
    /// infra/eventgrid-config: a pull (queue) subscription, as Workers.Notification consumes it,
    /// and a push subscription to <see cref="WebhookReceiver"/>, standing in for analytics.</summary>
    public const string OrderEventsTopic = "order-events";

    public const string NotificationsSubscription = "notifications";

    /// <summary>A namespace topic of its own for EventGridEmulatorNamespaceTopicTests, shaped like
    /// order-events (one pull subscription plus one push subscription), so the probes never
    /// receive, and so never take, events the Orders.Api tests publish.</summary>
    public const string EmulatorProbeTopic = "emulator-probe";

    public const string EmulatorProbeSubscription = "probe-queue";

    /// <summary>The emulator's root, the namespace endpoint EventGridSenderClient and
    /// EventGridReceiverClient take.</summary>
    public Uri EventGridNamespaceEndpoint => new($"http://{_eventGridContainer.Hostname}:{_eventGridContainer.GetMappedPublicPort(6500)}");

    public string ServiceBusConnectionString => _serviceBusContainer.GetConnectionString();

    public string ServiceBusAdminConnectionString => _serviceBusContainer.GetHttpConnectionString();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, configBuilder) =>
        {
            configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:OrdersDb"] = _sqlContainer.GetConnectionString(),
                ["ServiceBus:ConnectionString"] = _serviceBusContainer.GetConnectionString(),
                ["ServiceBus:AdminConnectionString"] = _serviceBusContainer.GetHttpConnectionString(),
                ["EventGrid:Endpoint"] = EventGridNamespaceEndpoint.ToString(),
                ["EventGrid:TopicName"] = OrderEventsTopic,
                ["EventGrid:AccessKey"] = "test-key",
                ["InternalAuth:ApiKey"] = InternalApiKey,
                ["PartnerAuth:SigningKey"] = SigningKey,
                [$"PartnerAuth:Clients:{PartnerClientId}"] = PartnerClientSecret,
                [$"PartnerAuth:Clients:{StorefrontClientId}"] = StorefrontClientSecret,
                [$"PartnerAuth:Clients:{OtherPartnerClientId}"] = OtherPartnerClientSecret,
                ["Serilog:MinimumLevel:Override:MassTransit"] = "Debug",
                ["InventoryApi:BaseUrl"] = "http://inventory.test",
                // Fast retries, so the outage tests are quick; a breaker that needs many calls, so
                // one outage test can't open it for the rest of the collection.
                ["DownstreamHttp:Resilience:AttemptTimeout:Timeout"] = "00:00:02",
                ["DownstreamHttp:Resilience:TotalRequestTimeout:Timeout"] = "00:00:05",
                ["DownstreamHttp:Resilience:Retry:Delay"] = "00:00:00.010",
                ["DownstreamHttp:Resilience:Retry:MaxRetryAttempts"] = "2",
                ["DownstreamHttp:Resilience:CircuitBreaker:MinimumThroughput"] = "1000",
            });
        });
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient<InventoryApiClient>().ConfigurePrimaryHttpMessageHandler(() => Inventory);
            services.AddSingleton<ILogEventSink>(Logs);
            services.ConfigureDbContext<OrdersDbContext>(options => options.AddInterceptors(SqlCommands));
        });
    }

    /// <summary>
    /// Milestone 7: changes one configuration value of the RUNNING host and raises its reload
    /// token, as an appsettings edit or an Azure App Configuration refresh would. Set on every
    /// provider; the test's in-memory one is last, so it wins over appsettings.json even after the
    /// JSON file is re-read. Restore the original value when done: the host is shared by the
    /// collection (whose tests run one at a time).
    /// </summary>
    public void SetConfiguration(string key, string? value)
    {
        var configuration = (IConfigurationRoot)Services.GetRequiredService<IConfiguration>();
        configuration[key] = value;
        configuration.Reload();
    }

    /// <summary>Runs <paramref name="action"/> against a fresh, DI-resolved DbContext scoped to
    /// the running application, and disposes the scope afterward.
    /// <para>
    /// A test's checks run while the app's background services (the Event Grid outbox dispatcher,
    /// MassTransit's outbox delivery) update the same rows, so SQL Server can pick the test's own
    /// query as a deadlock victim (error 1205; seen on 2022-CU27-GDR2 in
    /// <c>ConcurrentDuplicates_PlaceExactlyOneOrder_AndTheRestReplayIt</c>'s outbox count). Since
    /// Milestone 7c this context is the app's own, with its deadlock-retrying execution strategy
    /// (ADR 0031), which runs each query or SaveChanges again after a 1205; Milestone 7b's retry
    /// loop here is gone.
    /// </para>
    /// </summary>
    public async Task<TResult> WithDbContextAsync<TResult>(Func<OrdersDbContext, Task<TResult>> action)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
        return await action(db);
    }

    /// <summary>The connection string of the Orders database the host uses, for a test that needs
    /// a connection of its own outside the app (Milestone 7c's deadlock tests).</summary>
    public string OrdersDbConnectionString => _sqlContainer.GetConnectionString();

    /// <summary>An HttpClient carrying a client-credentials bearer token for the
    /// <see cref="PartnerClientId"/> client -- the /v1/orders route group is protected by the
    /// "PartnerApi" authorization policy.</summary>
    public Task<HttpClient> CreateAuthorizedClientAsync() => CreateAuthorizedClientAsync(PartnerClientId, PartnerClientSecret);

    public async Task<HttpClient> CreateAuthorizedClientAsync(string clientId, string clientSecret)
    {
        var client = CreateClient();

        var tokenResponse = await client.PostAsync("/connect/token", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
            }));
        tokenResponse.EnsureSuccessStatusCode();

        var payload = await tokenResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var accessToken = payload.GetProperty("access_token").GetString();

        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    /// <summary>
    /// Receives from order-placed-trigger until a message whose body contains
    /// <paramref name="expectedBodyFragment"/> arrives, completing it and every other message
    /// along the way. Every test in the collection that places an order leaves an OrderPlaced on
    /// this shared queue, so "the next message" is not necessarily the one a test just caused.
    /// Returns null if none matches within <paramref name="timeout"/>.
    /// </summary>
    public async Task<ServiceBusReceivedMessage?> ReceiveFromOrderPlacedTriggerAsync(string expectedBodyFragment, TimeSpan timeout)
    {
        await using var client = new ServiceBusClient(ServiceBusConnectionString);
        await using var receiver = client.CreateReceiver("order-placed-trigger");

        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var message = await receiver.ReceiveMessageAsync(deadline - DateTime.UtcNow);
            if (message is null)
            {
                break;
            }

            await receiver.CompleteMessageAsync(message);
            if (message.Body.ToString().Contains(expectedBodyFragment))
            {
                return message;
            }
        }

        return null;
    }

    /// <summary>An HttpClient that authenticates the way the Processing-layer workers do, with
    /// the X-Internal-Api-Key header -- the /v1/internal route group requires the
    /// "InternalService" policy, not a partner token.</summary>
    public HttpClient CreateInternalClient()
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(BuildingBlocks.ServiceAuth.InternalServiceAuthDefaults.HeaderName, InternalApiKey);
        return client;
    }

    /// <summary>
    /// Receives from the notifications pull subscription until the CloudEvent with
    /// <paramref name="cloudEventId"/> arrives, acknowledging it and everything before it (other
    /// tests' orders land on the same subscription and nothing else consumes it). Null if it
    /// doesn't arrive within <paramref name="timeout"/>.
    /// </summary>
    public async Task<Azure.Messaging.CloudEvent?> ReceiveFromNotificationsAsync(string cloudEventId, TimeSpan timeout)
    {
        var receiver = new Azure.Messaging.EventGrid.Namespaces.EventGridReceiverClient(
            EventGridNamespaceEndpoint, OrderEventsTopic, NotificationsSubscription, new Azure.AzureKeyCredential("test-key"));
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            while (true)
            {
                Azure.Messaging.EventGrid.Namespaces.ReceiveResult result = await receiver.ReceiveAsync(maxEvents: 1, cancellationToken: cts.Token);
                foreach (var detail in result.Details)
                {
                    await receiver.AcknowledgeAsync([detail.BrokerProperties.LockToken]);
                    if (detail.Event.Id == cloudEventId)
                    {
                        return detail.Event;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Stops the Event Grid emulator container to simulate an outage -- used by the
    /// outbox-retry test. The Service Bus leg is entirely independent, so it is unaffected.</summary>
    public Task StopEventGridAsync() => _eventGridContainer.StopAsync();

    public Task StartEventGridAsync() => _eventGridContainer.StartAsync();

    async Task IAsyncLifetime.InitializeAsync()
    {
        WebhookReceiver = await TestWebhookReceiver.StartAsync();

        _eventGridConfigPath = Path.Combine(Path.GetTempPath(), $"eventgrid-test-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(_eventGridConfigPath, $$"""
            {
              "Topics": {
                "order-events": [
                  "pull://{{NotificationsSubscription}}",
                  "http://{{TestWebhookReceiver.HostAlias}}:{{WebhookReceiver.Port}}/eventgrid-webhook"
                ],
                "{{EmulatorProbeTopic}}": [
                  "pull://{{EmulatorProbeSubscription}}",
                  "http://{{TestWebhookReceiver.HostAlias}}:{{WebhookReceiver.Port}}/eventgrid-webhook"
                ]
              }
            }
            """);

        // A fixed (but free) host port rather than assignRandomHostPort: EventGridOutboxRetryTests
        // stops and restarts this container, and Docker would otherwise hand the restarted
        // container a new random port that the app's already-built EventGridSenderClient
        // doesn't know about.
        // host.docker.internal is a Docker Desktop name; Docker Engine on Linux (CI) has no such
        // host unless it's mapped. host-gateway is the daemon's own alias for the host, on both.
        _eventGridContainer = new ContainerBuilder(TestImages.EventGridEmulator)
            .WithPortBinding(GetFreeTcpPort(), 6500)
            .WithExtraHost(TestWebhookReceiver.HostAlias, "host-gateway")
            .WithBindMount(_eventGridConfigPath, "/app/appsettings.json")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(6500))
            .Build();

        await Task.WhenAll(
            _sqlContainer.StartAsync(),
            _serviceBusContainer.StartAsync(),
            _eventGridContainer.StartAsync());
    }

    private static int GetFreeTcpPort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await WebhookReceiver.DisposeAsync();
        await _eventGridContainer.DisposeAsync();
        await _serviceBusContainer.DisposeAsync();
        await _serviceBusDbContainer.DisposeAsync();
        await _serviceBusNetwork.DisposeAsync();
        await _sqlContainer.DisposeAsync();
        File.Delete(_eventGridConfigPath);
        await base.DisposeAsync();
    }
}

[CollectionDefinition(Name)]
public class OrdersApiCollection : ICollectionFixture<OrdersApiFixture>
{
    public const string Name = "Orders.Api integration tests";
}
