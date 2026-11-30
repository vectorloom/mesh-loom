namespace Orders.Api.Tests;

/// <summary>
/// The observability containers' compose settings that the Milestone 6 probe showed are needed
/// (docs/architecture.md section 2d).
/// </summary>
public class ObservabilityComposeTests
{
    /// <summary>
    /// Seq is the trace store the E2E trace queries sign in to with SEQ_ADMIN_PASSWORD. A plain
    /// SEQ_FIRSTRUN_ADMINPASSWORD must be changed at the first login (a fresh volume answered 401
    /// "A password change is required"), so compose passes the password as a first-run hash.
    /// </summary>
    [Fact]
    public void Seq_GetsItsFirstRunPasswordAsAHash()
    {
        var seq = ComposeServiceBlock("seq");

        Assert.Contains("SEQ_ADMIN_PASSWORD: ${SEQ_ADMIN_PASSWORD:?", seq);
        Assert.Contains("SEQ_FIRSTRUN_ADMINPASSWORDHASH", seq);
        Assert.Contains("seqsvr config hash", seq);
        Assert.DoesNotContain("SEQ_FIRSTRUN_ADMINPASSWORD:", seq);
    }

    /// <summary>All fourteen .NET hosts (the gateway since Milestone 7, Workers.Erp since 7b), with the service name each
    /// passes to AddObservability.</summary>
    public static TheoryData<string, string> DotNetServices => new()
    {
        { "inventory-api", "Inventory.Api" },
        { "shipping-api", "Shipping.Api" },
        { "legacy-erp-adapter", "LegacyErp.Adapter" },
        { "fake-payment-gateway", "FakePaymentGateway" },
        { "fake-shipping-carrier", "FakeShippingCarrier" },
        { "orders-api", "Orders.Api" },
        { "workers-inventory", "Workers.Inventory" },
        { "workers-payment", "Workers.Payment" },
        { "workers-shipping", "Workers.Shipping" },
        { "workers-notification", "Workers.Notification" },
        { "workers-erp", "Workers.Erp" },
        { "order-fulfillment-orchestrator", "OrderFulfillment.Orchestrator" },
        { "storefront-web", "Storefront.Web" },
        { "api-gateway", "Gateway" },
    };

    /// <summary>Every .NET service sends OTLP to the collector under its own service name. For the
    /// orchestrator the variables are read by the Functions host as well as the worker.</summary>
    [Theory]
    [MemberData(nameof(DotNetServices))]
    public void EveryService_ExportsOtlpToTheCollector_UnderItsServiceName(string composeService, string serviceName)
    {
        var block = ComposeServiceBlock(composeService);

        Assert.Contains("OTEL_EXPORTER_OTLP_ENDPOINT: http://otel-collector:4317", block);
        Assert.Contains($"OTEL_SERVICE_NAME: {serviceName}", block);
    }

    [Fact]
    public void EveryBuiltService_IsCovered()
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot(), "infra", "docker-compose.yml"));
        var built = lines.Select((line, i) => (line, i))
            .Where(x => x.line == "    build:")
            .Select(x => lines.Take(x.i).Last(l => l.StartsWith("  ") && !l.StartsWith("   ") && l.TrimEnd().EndsWith(':')).Trim().TrimEnd(':'))
            .ToHashSet();

        Assert.Equal(built.Order(), DotNetServices.Select(row => (string)row[0]).Order());
    }

    /// <summary>The collector fans traces out to the dashboard and Seq, and metrics and logs to the
    /// dashboard only (Seq gets logs from Serilog).</summary>
    [Fact]
    public void Collector_SendsTracesToTheDashboardAndSeq_MetricsAndLogsToTheDashboard()
    {
        var config = File.ReadAllText(Path.Combine(RepoRoot(), "infra", "otel-collector", "config.yaml"));

        Assert.Contains("endpoint: aspire-dashboard:18889", config);
        Assert.Contains("endpoint: http://seq:5341/ingest/otlp", config);
        Assert.Matches(@"traces:\s+receivers: \[otlp\]\s+processors: \[batch\]\s+exporters: \[otlp/aspire, otlphttp/seq\]", config);
        Assert.Matches(@"metrics:\s+receivers: \[otlp\]\s+processors: \[batch\]\s+exporters: \[otlp/aspire\]", config);
        Assert.Matches(@"logs:\s+receivers: \[otlp\]\s+processors: \[batch\]\s+exporters: \[otlp/aspire\]", config);
        Assert.Contains("./otel-collector/config.yaml:/etc/otelcol/config.yaml:ro", ComposeServiceBlock("otel-collector"));
    }

    /// <summary>The lines of one service in infra/docker-compose.yml.</summary>
    internal static string ComposeServiceBlock(string serviceName)
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot(), "infra", "docker-compose.yml"));
        var start = Array.FindIndex(lines, line => line == $"  {serviceName}:");
        Assert.True(start >= 0, $"Service {serviceName} not found in docker-compose.yml.");
        return string.Join("\n", lines.Skip(start + 1).TakeWhile(line => line.Length == 0 || line.StartsWith("   ") || line.StartsWith("  #")));
    }

    internal static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "build-all.sh")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repo root (build-all.sh) not found.");
    }
}
