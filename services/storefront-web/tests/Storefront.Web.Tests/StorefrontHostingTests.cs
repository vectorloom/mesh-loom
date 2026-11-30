using System.Text.RegularExpressions;
using MeshLoom.Testing;

namespace Storefront.Web.Tests;

/// <summary>
/// The Storefront's Dockerfile and compose service: exact image pins (the same rule as compose's
/// x-images and TestImages.cs; these two images are build stages, so they're pinned here rather
/// than compared there), and the shape the BFF needs: healthy APIs first, secrets from infra/.env
/// only, never the internal API key.
/// </summary>
public sealed class StorefrontHostingTests
{
    [Fact]
    public void Dockerfile_PinsExactSdkAndRuntimeImages()
    {
        var dockerfile = File.ReadAllText(Path.Combine(RepoRoot.Path, "services", "storefront-web", "Dockerfile"));
        var froms = Regex.Matches(dockerfile, @"^FROM\s+(\S+)", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();

        Assert.Equal(2, froms.Count);
        Assert.Matches(@"^mcr\.microsoft\.com/dotnet/sdk:\d+\.\d+\.\d+@sha256:[0-9a-f]{64}$", froms[0]);
        Assert.Matches(@"^mcr\.microsoft\.com/dotnet/aspnet:\d+\.\d+\.\d+@sha256:[0-9a-f]{64}$", froms[1]);
    }

    [Fact]
    public void ComposeService_WaitsForTheApis_TakesItsSecretsFromDotEnv_AndHasNoInternalKey()
    {
        var service = ComposeServiceBlock("storefront-web");

        // Milestone 7: Orders.Api through the gateway; Inventory.Api reads stay direct.
        Assert.Matches(new Regex(@"api-gateway:\s+condition: service_healthy"), service);
        Assert.Matches(new Regex(@"inventory-api:\s+condition: service_healthy"), service);
        Assert.Contains("OrdersApi__BaseUrl: http://api-gateway:8080", service);
        Assert.Contains("InventoryApi__BaseUrl: http://inventory-api:8080", service);
        Assert.DoesNotContain("http://orders-api:8080", service);
        Assert.Contains("OrdersApi__ClientSecret: ${STOREFRONT_CLIENT_SECRET:?", service);
        Assert.Contains("Password=${STOREFRONT_SVC_PASSWORD:?", service);
        Assert.DoesNotContain("INTERNAL_API_KEY", service);
        Assert.DoesNotContain("InternalAuth", service);
        Assert.Contains("/health/ready", service);

        // Milestone 6: incoming trace context is accepted locally, as an explicit setting (false
        // for a public-facing Storefront in Azure).
        Assert.Contains("Observability__AcceptIncomingTraceContext: \"true\"", service);
    }

    /// <summary>The lines of one service in infra/docker-compose.yml.</summary>
    private static string ComposeServiceBlock(string serviceName)
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot.Path, "infra", "docker-compose.yml"));
        var start = Array.FindIndex(lines, line => line == $"  {serviceName}:");
        Assert.True(start >= 0, $"Service {serviceName} not found in docker-compose.yml.");
        return string.Join("\n", lines.Skip(start + 1).TakeWhile(line => line.Length == 0 || line.StartsWith("   ") || line.StartsWith("  #")));
    }
}
