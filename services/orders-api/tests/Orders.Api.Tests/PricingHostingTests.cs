using System.Text.RegularExpressions;

namespace Orders.Api.Tests;

/// <summary>Milestone 6b: Orders.Api reaches Inventory.Api in compose and in its image.</summary>
public class PricingHostingTests
{
    [Fact]
    public void Compose_PointsOrdersApiAtInventoryApi_AndStartsItAfterInventoryIsHealthy()
    {
        var block = ObservabilityComposeTests.ComposeServiceBlock("orders-api");

        Assert.Contains("InventoryApi__BaseUrl: http://inventory-api:8080", block);
        Assert.Matches(new Regex(@"inventory-api:\s+condition: service_healthy"), block);
    }

    /// <summary>Orders.Api now references Inventory.Contracts, so its image build must copy it
    /// (both the restore-layer project file and the sources).</summary>
    [Fact]
    public void TheDockerfile_CopiesInventoryContracts()
    {
        var dockerfile = File.ReadAllText(Path.Combine(ObservabilityComposeTests.RepoRoot(), "services", "orders-api", "Dockerfile"));

        Assert.Contains("COPY services/inventory-api/src/Inventory.Contracts/Inventory.Contracts.csproj services/inventory-api/src/Inventory.Contracts/", dockerfile);
        Assert.Contains("COPY services/inventory-api/src/Inventory.Contracts/ services/inventory-api/src/Inventory.Contracts/", dockerfile);
    }
}
