using System.Text.RegularExpressions;

namespace Gateway.Tests;

/// <summary>
/// The gateway's compose service and Dockerfile (Milestone 7): it waits for a healthy Orders.Api,
/// takes Orders.Api's signing key from infra/.env (no new secret, never the internal key), proxies to
/// orders-api by configuration, and its image stages are pinned like every other Dockerfile's
/// (DockerfileImagesArePinnedTests checks the digests and versions for all of them).
/// </summary>
public sealed class GatewayHostingTests
{
    [Fact]
    public void ComposeService_WaitsForOrdersApi_TakesTheSigningKeyFromDotEnv_AndHasNoInternalKey()
    {
        var service = ComposeServiceBlock("api-gateway");

        Assert.Contains("dockerfile: services/api-gateway/Dockerfile", service);
        Assert.Matches(new Regex(@"orders-api:\s+condition: service_healthy"), service);
        Assert.Contains("PartnerAuth__SigningKey: ${ORDERS_PARTNER_SIGNING_KEY:?", service);
        Assert.Contains("ReverseProxy__Clusters__orders-api__Destinations__primary__Address: http://orders-api:8080", service);
        Assert.Contains("Observability__AcceptIncomingTraceContext: \"true\"", service);
        Assert.Contains("OTEL_SERVICE_NAME: Gateway", service);
        Assert.Contains("\"5100:8080\"", service);
        Assert.Contains("/health/ready", service);
        Assert.DoesNotContain("INTERNAL_API_KEY", service);
        Assert.DoesNotContain("InternalAuth", service);
        Assert.DoesNotContain("CLIENT_SECRET", service);
    }

    [Fact]
    public void Dockerfile_BuildsFromTheRepoRoot_OnPinnedImages()
    {
        var dockerfile = File.ReadAllText(Path.Combine(RepoRoot(), "services", "api-gateway", "Dockerfile"));
        var froms = Regex.Matches(dockerfile, @"^FROM\s+(\S+)", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();

        Assert.Equal(2, froms.Count);
        Assert.Matches(@"^mcr\.microsoft\.com/dotnet/sdk:\d+\.\d+\.\d+@sha256:[0-9a-f]{64}$", froms[0]);
        Assert.Matches(@"^mcr\.microsoft\.com/dotnet/aspnet:\d+\.\d+\.\d+@sha256:[0-9a-f]{64}$", froms[1]);
        Assert.Contains("COPY Directory.Build.props Directory.Packages.props global.json ./", dockerfile);
        Assert.Contains("ENTRYPOINT [\"dotnet\", \"Gateway.dll\"]", dockerfile);
    }

    private static string ComposeServiceBlock(string serviceName)
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot(), "infra", "docker-compose.yml"));
        var start = Array.FindIndex(lines, line => line == $"  {serviceName}:");
        Assert.True(start >= 0, $"Service {serviceName} not found in docker-compose.yml.");
        return string.Join("\n", lines.Skip(start + 1).TakeWhile(line => line.Length == 0 || line.StartsWith("   ", StringComparison.Ordinal) || line.StartsWith("  #", StringComparison.Ordinal)));
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "build-all.sh")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repo root (build-all.sh) not found.");
    }
}
