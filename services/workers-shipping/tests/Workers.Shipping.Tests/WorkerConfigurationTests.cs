using System.Text.Json;
using BuildingBlocks.Messaging.Workers;
using MeshLoom.Testing.Workers;
using Microsoft.Extensions.Configuration;

namespace Workers.Shipping.Tests;

/// <summary>
/// Worker:MaxDeliveryCount is only meaningful if it matches the queue's real MaxDeliveryCount in
/// infra/servicebus-config/Config.json, and the shipped appsettings.json must agree with both and
/// carry the documented delayed-redelivery intervals.
/// </summary>
public class WorkerConfigurationTests
{
    private static string AppSettingsPath =>
        Path.Combine(WorkerTestSettings.RepoRoot(), "services", "workers-shipping", "src", "Workers.Shipping", "appsettings.json");

    [Fact]
    public void MaxDeliveryCount_MatchesConfigJson_AndAppSettings()
    {
        var options = new WorkerOptions();

        using var configJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "servicebus-config", "Config.json")));
        var queue = configJson.RootElement.GetProperty("UserConfig").GetProperty("Namespaces")[0].GetProperty("Queues")
            .EnumerateArray()
            .Single(q => q.GetProperty("Name").GetString() == options.ShippingQueue);
        Assert.Equal(queue.GetProperty("Properties").GetProperty("MaxDeliveryCount").GetInt32(), options.MaxDeliveryCount);

        var bound = Bind();
        Assert.Equal(options.MaxDeliveryCount, bound.MaxDeliveryCount);
        Assert.Equal(options.ShippingQueue, bound.ShippingQueue);
    }

    [Fact]
    public void AppSettings_BindsTheDocumentedDelayedRedeliveryIntervals()
    {
        Assert.Equal(WorkerEndpointOptions.DefaultDelayedRedeliveryIntervals, Bind().DelayedRedeliveryIntervals);
    }

    private static WorkerOptions Bind() =>
        new ConfigurationBuilder().AddJsonFile(AppSettingsPath).Build()
            .GetSection(WorkerOptions.SectionName).Get<WorkerOptions>()!;
}
