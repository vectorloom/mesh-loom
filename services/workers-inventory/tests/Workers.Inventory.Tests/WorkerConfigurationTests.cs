using System.Text.Json;
using BuildingBlocks.Messaging.Workers;
using MeshLoom.Testing.Workers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Workers.Inventory.Clients;

namespace Workers.Inventory.Tests;

/// <summary>
/// Worker:MaxDeliveryCount is only meaningful if it matches the queue's real MaxDeliveryCount in
/// infra/servicebus-config/Config.json, and the shipped appsettings.json must agree with both and
/// carry the documented delayed-redelivery intervals.
/// </summary>
public class WorkerConfigurationTests
{
    private static string AppSettingsPath =>
        Path.Combine(WorkerTestSettings.RepoRoot(), "services", "workers-inventory", "src", "Workers.Inventory", "appsettings.json");

    [Fact]
    public void MaxDeliveryCount_MatchesConfigJson_AndAppSettings()
    {
        var options = new WorkerOptions();

        using var configJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "servicebus-config", "Config.json")));
        var queue = configJson.RootElement.GetProperty("UserConfig").GetProperty("Namespaces")[0].GetProperty("Queues")
            .EnumerateArray()
            .Single(q => q.GetProperty("Name").GetString() == options.InventoryQueue);
        Assert.Equal(queue.GetProperty("Properties").GetProperty("MaxDeliveryCount").GetInt32(), options.MaxDeliveryCount);

        var bound = Bind();
        Assert.Equal(options.MaxDeliveryCount, bound.MaxDeliveryCount);
        Assert.Equal("inventory-queue", bound.InventoryQueue);
    }

    [Fact]
    public void AppSettings_BindsTheDocumentedDelayedRedeliveryIntervals()
    {
        Assert.Equal(WorkerEndpointOptions.DefaultDelayedRedeliveryIntervals, Bind().DelayedRedeliveryIntervals);
    }

    [Fact]
    public void DownstreamClient_UsesTheConfiguredConnectTimeout_BelowTheAttemptTimeout()
    {
        var configuration = new ConfigurationBuilder().AddJsonFile(AppSettingsPath).Build();
        var connectTimeout = DownstreamHttpExtensions.ConnectTimeout(configuration);
        Assert.Equal(DownstreamHttpExtensions.DefaultConnectTimeout, connectTimeout);
        Assert.True(
            connectTimeout < configuration.GetValue<TimeSpan>("DownstreamHttp:Resilience:AttemptTimeout:Timeout"),
            "The connect timeout must be shorter than the per-attempt timeout, or it never fires first.");

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddInventoryWorker(configuration);
        using var provider = services.BuildServiceProvider();

        var primary = Assert.IsType<SocketsHttpHandler>(WorkerTestSettings.PrimaryHandler(provider, nameof(InventoryApiClient)));
        Assert.Equal(connectTimeout, primary.ConnectTimeout);
        Assert.NotNull(primary.ConnectCallback);
    }

    [Fact]
    public void AppSettings_NoLongerConfigureOrdersApi()
    {
        // The saga owns the order's status since Milestone 4; this worker never calls Orders.Api.
        var configuration = new ConfigurationBuilder().AddJsonFile(AppSettingsPath).Build();
        Assert.False(configuration.GetSection("OrdersApi").Exists());
    }

    private static WorkerOptions Bind() =>
        new ConfigurationBuilder().AddJsonFile(AppSettingsPath).Build()
            .GetSection(WorkerOptions.SectionName).Get<WorkerOptions>()!;
}
