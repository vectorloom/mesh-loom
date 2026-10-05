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
