using System.Text.Json;
using System.Text.RegularExpressions;

namespace OrderFulfillment.Tests;

/// <summary>
/// Pins the hosting findings of the Milestone 4 part 1 probe (docs/architecture.md section 2c), so
/// removing one of these settings fails here instead of as a 500 in compose.
/// </summary>
public sealed class HostingConfigurationTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    [Fact]
    public void Dockerfile_PinsTheNet10IsolatedFunctionsImage()
    {
        var dockerfile = File.ReadAllText(Path.Combine(RepoRoot, "services", "order-fulfillment-orchestrator", "Dockerfile"));

        // A full host version, not the floating 4-dotnet-isolated10.0 tag, and its digest. \r?
        // because a Multiline $ only matches before \n, and a CRLF checkout leaves a \r there.
        Assert.Matches(
            new Regex(@"^FROM mcr\.microsoft\.com/azure-functions/dotnet-isolated:4\.\d+\.\d+-\d+-dotnet-isolated10\.0@sha256:[0-9a-f]{64} AS runtime\r?$", RegexOptions.Multiline),
            dockerfile);
    }

    [Fact]
    public void ComposeOrchestrator_HasWhatTheProbeShowedItNeeds()
    {
        var service = ComposeServiceBlock("order-fulfillment-orchestrator");

        // Without it the Durable client binding throws "Webhooks are not configured" outside Azure.
        Assert.Contains("WEBSITE_HOSTNAME:", service);
        Assert.Matches(new Regex(@"ServiceBusConnection: "".*UseDevelopmentEmulator=true"""), service);
        Assert.Matches(new Regex(@"AzureWebJobsStorage: "".*azurite:10000"), service);

        // Milestone 5: with the default 5-minute app-lease acquire interval, a recreated container
        // ran no saga for up to 5 minutes (the killed one's lease was still valid at its first try).
        Assert.Contains(@"AzureFunctionsJobHost__extensions__durableTask__appLeaseOptions__acquireInterval: ""00:00:10""", service);
    }

    [Fact]
    public void HostJson_HasTheRoutePrefixAndHubName()
    {
        using var hostJson = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(RepoRoot, "services", "order-fulfillment-orchestrator", "src", "OrderFulfillment.Orchestrator", "host.json")));
        var extensions = hostJson.RootElement.GetProperty("extensions");

        // Empty, so the health functions are /health and /health/ready like every other service.
        Assert.Equal(string.Empty, extensions.GetProperty("http").GetProperty("routePrefix").GetString());
        Assert.Equal("OrderFulfillment", extensions.GetProperty("durableTask").GetProperty("hubName").GetString());
    }

    /// <summary>
    /// Milestone 6 probe (docs/architecture.md section 2d): Durable Functions' Distributed Tracing
    /// V2 works on the isolated worker with the pinned packages and Azurite. The host then emits
    /// create_orchestration, orchestration and activity spans that continue the trigger's trace,
    /// and exports them over OTLP when the container has OTEL_EXPORTER_OTLP_ENDPOINT. Without this
    /// setting the orchestration and its activities would be missing from the order's trace.
    /// </summary>
    [Fact]
    public void HostJson_EnablesDurableDistributedTracingV2()
    {
        using var hostJson = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(RepoRoot, "services", "order-fulfillment-orchestrator", "src", "OrderFulfillment.Orchestrator", "host.json")));
        var tracing = hostJson.RootElement.GetProperty("extensions").GetProperty("durableTask").GetProperty("tracing");

        Assert.Equal("OpenTelemetry", hostJson.RootElement.GetProperty("telemetryMode").GetString());
        Assert.True(tracing.GetProperty("distributedTracingEnabled").GetBoolean());
        Assert.Equal("V2", tracing.GetProperty("version").GetString());
    }

    [Fact]
    public void FulfillmentRepliesQueue_IsDeclaredInConfigJson()
    {
        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "servicebus-config", "Config.json")));
        var queues = config.RootElement.GetProperty("UserConfig").GetProperty("Namespaces")[0].GetProperty("Queues")
            .EnumerateArray().Select(q => q.GetProperty("Name").GetString());

        Assert.Contains(Orchestrator.OrchestratorSettings.FulfillmentRepliesQueue, queues);
    }

    /// <summary>The lines of one service in infra/docker-compose.yml, from its key to the next
    /// two-space-indented key.</summary>
    private static string ComposeServiceBlock(string serviceName)
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot, "infra", "docker-compose.yml"));
        var start = Array.FindIndex(lines, line => line == $"  {serviceName}:");
        Assert.True(start >= 0, $"Service {serviceName} not found in docker-compose.yml.");
        var block = lines.Skip(start + 1).TakeWhile(line => line.Length == 0 || line.StartsWith("   ") || line.StartsWith("  #"));
        return string.Join("\n", block);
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
