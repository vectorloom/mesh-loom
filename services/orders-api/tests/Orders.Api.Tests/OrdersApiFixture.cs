using System.Net.Http.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Orders.Infrastructure;
using Testcontainers.MsSql;
using Testcontainers.ServiceBus;

namespace Orders.Api.Tests;

/// <summary>
/// Boots real infrastructure for the whole test collection -- SQL Server, the Service Bus
/// emulator (Testcontainers.ServiceBus, reusing the same Config.json docker-compose provisions),
/// and the Event Grid emulator (a generic container, since no Testcontainers module exists for
/// it) -- and hosts Orders.Api against all three via WebApplicationFactory, per
/// docs/coding-standards.md ("Api.Tests for integration tests -- WebApplicationFactory&lt;Program&gt;
/// + Testcontainers"). A TestWebhookReceiver stands in for docker-compose's analytics-sink
/// container so tests can assert exactly what Event Grid delivered.
/// </summary>
public class OrdersApiFixture : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly MsSqlContainer _sqlContainer = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();

    private readonly ServiceBusContainer _serviceBusContainer = new ServiceBusBuilder(
            "mcr.microsoft.com/azure-messaging/servicebus-emulator:latest")
        .WithAcceptLicenseAgreement(true)
        .WithConfig(Path.Combine(AppContext.BaseDirectory, "servicebus-config", "Config.json"))
        .Build();

    private IContainer _eventGridContainer = null!;
    private string _eventGridConfigPath = null!;

    public TestWebhookReceiver WebhookReceiver { get; private set; } = null!;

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
                ["EventGrid:Endpoint"] = $"http://localhost:{_eventGridContainer.GetMappedPublicPort(6500)}/order-events/api/events",
                ["EventGrid:AccessKey"] = "test-key",
                ["Serilog:MinimumLevel:Override:MassTransit"] = "Debug",
            });
        });
    }

    /// <summary>Runs <paramref name="action"/> against a fresh, DI-resolved DbContext scoped to
    /// the running application, and disposes the scope afterward.</summary>
    public async Task<TResult> WithDbContextAsync<TResult>(Func<OrdersDbContext, Task<TResult>> action)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
        return await action(db);
    }

    /// <summary>An HttpClient carrying a client-credentials bearer token for the
    /// "partner-storefront" client configured in appsettings.json -- the /v1/orders route group
    /// is protected by the "PartnerApi" authorization policy.</summary>
    public async Task<HttpClient> CreateAuthorizedClientAsync()
    {
        var client = CreateClient();

        var tokenResponse = await client.PostAsync("/connect/token", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = "partner-storefront",
                ["client_secret"] = "local-dev-secret-1",
            }));
        tokenResponse.EnsureSuccessStatusCode();

        var payload = await tokenResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var accessToken = payload.GetProperty("access_token").GetString();

        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        return client;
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
                  "http://host.docker.internal:{{WebhookReceiver.Port}}/eventgrid-webhook"
                ]
              }
            }
            """);

        _eventGridContainer = new ContainerBuilder("workleap/eventgridemulator:latest")
            .WithPortBinding(6500, assignRandomHostPort: true)
            .WithBindMount(_eventGridConfigPath, "/app/appsettings.json")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(6500))
            .Build();

        await Task.WhenAll(
            _sqlContainer.StartAsync(),
            _serviceBusContainer.StartAsync(),
            _eventGridContainer.StartAsync());
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await WebhookReceiver.DisposeAsync();
        await _eventGridContainer.DisposeAsync();
        await _serviceBusContainer.DisposeAsync();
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
