using System.Text.Json;

namespace Workers.Inventory.Tests;

/// <summary>
/// Worker:MaxDeliveryCount is only meaningful if it matches the queue's real MaxDeliveryCount in
/// infra/servicebus-config/Config.json, and the shipped appsettings.json must agree with both.
/// </summary>
public class WorkerConfigurationTests
{
    [Fact]
    public void MaxDeliveryCount_MatchesConfigJson_AndAppSettings()
    {
        var options = new WorkerOptions();

        using var configJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "servicebus-config", "Config.json")));
        var queue = configJson.RootElement.GetProperty("UserConfig").GetProperty("Namespaces")[0].GetProperty("Queues")
            .EnumerateArray()
            .Single(q => q.GetProperty("Name").GetString() == options.OrderPlacedQueue);
        Assert.Equal(queue.GetProperty("Properties").GetProperty("MaxDeliveryCount").GetInt32(), options.MaxDeliveryCount);

        using var appSettings = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            FindRepoRoot(), "services", "workers-inventory", "src", "Workers.Inventory", "appsettings.json")));
        var worker = appSettings.RootElement.GetProperty("Worker");
        Assert.Equal(options.MaxDeliveryCount, worker.GetProperty("MaxDeliveryCount").GetInt32());
        Assert.Equal(options.OrderPlacedQueue, worker.GetProperty("OrderPlacedQueue").GetString());
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "build-all.sh")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repo root (build-all.sh) not found.");
    }
}
