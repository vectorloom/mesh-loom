using MeshLoom.Testing;

namespace Orders.Api.Tests;

/// <summary>
/// The pinned image tags live in two places that can't share code: infra/docker-compose.yml's
/// x-images anchors and TestImages.cs. Fail if they drift, so the tests keep exercising exactly
/// what the local stack runs.
/// </summary>
public class ComposeImagesMatchTestImagesTests
{
    [Theory]
    [InlineData("mssql", TestImages.MsSql)]
    [InlineData("servicebus-emulator", TestImages.ServiceBusEmulator)]
    [InlineData("eventgrid-emulator", TestImages.EventGridEmulator)]
    public void ComposeAnchor_MatchesTestImage(string anchorKey, string expectedImage)
    {
        var composeLines = File.ReadAllLines(Path.Combine(FindRepoRoot(), "infra", "docker-compose.yml"));

        var anchorLine = Assert.Single(composeLines, line => line.TrimStart().StartsWith($"{anchorKey}: &"));
        Assert.EndsWith($" {expectedImage}", anchorLine.TrimEnd());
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
