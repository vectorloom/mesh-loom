using System.Text.Json;
using BuildingBlocks.Messaging.Workers;
using Integration.EventBus.Commands;
using MeshLoom.Testing.Workers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Workers.Erp.Clients;

namespace Workers.Erp.Tests;

/// <summary>
/// Worker:MaxDeliveryCount is only meaningful if it matches erp-queue's real MaxDeliveryCount in
/// infra/servicebus-config/Config.json, and the shipped appsettings.json must agree with both and
/// carry the documented delayed-redelivery intervals and an explicit resilience configuration.
/// </summary>
public class WorkerConfigurationTests
{
    private static string AppSettingsPath =>
        Path.Combine(WorkerTestSettings.RepoRoot(), "services", "workers-erp", "src", "Workers.Erp", "appsettings.json");

    [Fact]
    public void TheQueue_IsTheCommandsQueue_AndMaxDeliveryCountMatchesConfigJsonAndAppSettings()
    {
        var options = new WorkerOptions();
        Assert.Equal(SubmitOrderToErp.QueueName, options.ErpQueue);

        using var configJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "servicebus-config", "Config.json")));
        var queue = configJson.RootElement.GetProperty("UserConfig").GetProperty("Namespaces")[0].GetProperty("Queues")
            .EnumerateArray()
            .Single(q => q.GetProperty("Name").GetString() == options.ErpQueue);
        Assert.Equal(queue.GetProperty("Properties").GetProperty("MaxDeliveryCount").GetInt32(), options.MaxDeliveryCount);

        var bound = Bind();
        Assert.Equal(options.MaxDeliveryCount, bound.MaxDeliveryCount);
        Assert.Equal(options.ErpQueue, bound.ErpQueue);
    }

    [Fact]
    public void AppSettings_BindsTheDocumentedDelayedRedeliveryIntervals()
    {
        Assert.Equal(WorkerEndpointOptions.DefaultDelayedRedeliveryIntervals, Bind().DelayedRedeliveryIntervals);
    }

    [Fact]
    public void AppSettings_SetsTheResilienceExplicitly_AndTheAdaptersBaseUrl()
    {
        var configuration = new ConfigurationBuilder().AddJsonFile(AppSettingsPath).Build();

        Assert.Equal("http://legacy-erp-adapter:8080", configuration[WorkerServiceCollectionExtensions.LegacyErpBaseUrlKey]);
        Assert.Equal(TimeSpan.FromSeconds(30), configuration.GetValue<TimeSpan>("DownstreamHttp:Resilience:TotalRequestTimeout:Timeout"));
        Assert.Equal(TimeSpan.FromSeconds(5), configuration.GetValue<TimeSpan>("DownstreamHttp:Resilience:AttemptTimeout:Timeout"));
        Assert.Equal(3, configuration.GetValue<int>("DownstreamHttp:Resilience:Retry:MaxRetryAttempts"));
        Assert.NotNull(configuration["DownstreamHttp:Resilience:CircuitBreaker:BreakDuration"]);
    }

    [Fact]
    public void TheErpClient_UsesTheConfiguredConnectTimeout_BelowTheAttemptTimeout()
    {
        var configuration = new ConfigurationBuilder().AddJsonFile(AppSettingsPath).Build();
        var connectTimeout = DownstreamHttpExtensions.ConnectTimeout(configuration);
        Assert.Equal(DownstreamHttpExtensions.DefaultConnectTimeout, connectTimeout);
        Assert.True(connectTimeout < configuration.GetValue<TimeSpan>("DownstreamHttp:Resilience:AttemptTimeout:Timeout"));

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddErpWorker(configuration);
        using var provider = services.BuildServiceProvider();

        var primary = Assert.IsType<SocketsHttpHandler>(WorkerTestSettings.PrimaryHandler(provider, nameof(LegacyErpClient)));
        Assert.Equal(connectTimeout, primary.ConnectTimeout);
        Assert.NotNull(primary.ConnectCallback);
    }

    private static WorkerOptions Bind() =>
        new ConfigurationBuilder().AddJsonFile(AppSettingsPath).Build()
            .GetSection(WorkerOptions.SectionName).Get<WorkerOptions>()!;
}
