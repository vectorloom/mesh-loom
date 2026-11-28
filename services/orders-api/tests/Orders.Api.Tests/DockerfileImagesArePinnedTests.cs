using System.Text.Json;
using System.Text.RegularExpressions;

namespace Orders.Api.Tests;

/// <summary>
/// The pin rule for every Dockerfile's base images (Milestone 6 part 5b), which
/// <see cref="ComposeImagesAreAllPinnedTests"/> doesn't see: build stages aren't compose images.
/// Eleven of the twelve Dockerfiles ran on the floating <c>dotnet/sdk:10.0</c> and
/// <c>dotnet/aspnet:10.0</c> until then, so a rebuild silently picked up whatever runtime the tag
/// pointed to (10.0.12 at the time, with a vulnerable shared-framework Pkcs). Each FROM names an
/// exact version; the versions are kept in one place by agreement: every SDK tag is global.json's
/// version, and every ASP.NET Core runtime tag is the same.
/// </summary>
public partial class DockerfileImagesArePinnedTests
{
    [Fact]
    public void EveryDockerfileFrom_IsAnExactVersion()
    {
        var froms = DockerfileFroms();

        Assert.Equal(12, froms.Select(f => f.Dockerfile).Distinct().Count());
        Assert.All(froms, from => Assert.True(IsExactVersion(from.Image), $"{from.Dockerfile}: FROM {from.Image} isn't pinned to an exact version."));
    }

    [Fact]
    public void EverySdkStage_IsGlobalJsonsSdk_AndEveryRuntimeStage_IsTheSameRuntime()
    {
        var froms = DockerfileFroms();
        var sdk = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "global.json")))
            .RootElement.GetProperty("sdk").GetProperty("version").GetString();

        var sdkTags = froms.Where(f => f.Image.StartsWith("mcr.microsoft.com/dotnet/sdk:", StringComparison.Ordinal)).ToList();
        Assert.Equal(12, sdkTags.Count);
        Assert.All(sdkTags, from => Assert.Equal($"mcr.microsoft.com/dotnet/sdk:{sdk}", from.Image));

        var runtimeTags = froms.Where(f => f.Image.StartsWith("mcr.microsoft.com/dotnet/aspnet:", StringComparison.Ordinal)).Select(f => f.Image).Distinct().ToList();
        Assert.Single(runtimeTags);
    }

    [Theory]
    [InlineData("mcr.microsoft.com/dotnet/aspnet:10.0.15", true)]
    [InlineData("mcr.microsoft.com/dotnet/sdk:10.0.404", true)]
    [InlineData("mcr.microsoft.com/azure-functions/dotnet-isolated:4.1055.300-12-dotnet-isolated10.0", true)]
    [InlineData("mcr.microsoft.com/dotnet/aspnet@sha256:aac50ceef10391e78a899e3d2ccd00bbafa2dcb56ccf4586cbccf00edb84fc21", true)]
    [InlineData("mcr.microsoft.com/dotnet/aspnet:10.0", false)]
    [InlineData("mcr.microsoft.com/dotnet/aspnet:10", false)]
    [InlineData("mcr.microsoft.com/dotnet/aspnet:latest", false)]
    [InlineData("mcr.microsoft.com/dotnet/aspnet", false)]
    [InlineData("mcr.microsoft.com/azure-functions/dotnet-isolated:4-dotnet-isolated10.0", false)]
    [InlineData("localhost:5000/team/image", false)]
    public void IsExactVersion_RejectsMissingLatestAndMajorMinorTags(string image, bool expected) =>
        Assert.Equal(expected, IsExactVersion(image));

    /// <summary>A digest, or a tag that starts with at least major.minor.patch (so
    /// <c>10.0.15</c> and <c>4.1055.300-12-dotnet-isolated10.0</c>, not <c>10.0</c>,
    /// <c>4-dotnet-isolated10.0</c> or <c>latest</c>). A registry port isn't a tag.</summary>
    private static bool IsExactVersion(string image)
    {
        if (image.Contains("@sha256:", StringComparison.Ordinal))
        {
            return true;
        }

        var lastSegment = image[(image.LastIndexOf('/') + 1)..];
        var colon = lastSegment.IndexOf(':');
        return colon > 0 && ExactVersionTag().IsMatch(lastSegment[(colon + 1)..]);
    }

    /// <summary>Every FROM image in services/*/Dockerfile, skipping references to an earlier stage.</summary>
    private static List<(string Dockerfile, string Image)> DockerfileFroms()
    {
        var froms = new List<(string, string)>();
        foreach (var path in Directory.GetFiles(Path.Combine(RepoRoot(), "services"), "Dockerfile", SearchOption.AllDirectories)
                     .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")))
        {
            var stages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match from in FromPattern().Matches(File.ReadAllText(path)))
            {
                var image = from.Groups[1].Value;
                if (!stages.Contains(image))
                {
                    froms.Add((Path.GetRelativePath(RepoRoot(), path).Replace('\\', '/'), image));
                }

                if (from.Groups[2].Success)
                {
                    stages.Add(from.Groups[2].Value);
                }
            }
        }

        return froms;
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

    [GeneratedRegex(@"^FROM\s+(?:--platform=\S+\s+)?(\S+)(?:\s+AS\s+(\S+))?\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex FromPattern();

    [GeneratedRegex(@"^\d+\.\d+\.\d+([.-].*)?$")]
    private static partial Regex ExactVersionTag();
}
