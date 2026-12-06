using System.Text.RegularExpressions;

namespace Orders.Api.Tests;

/// <summary>
/// The pin rule for every image docker-compose runs, not only the ones Testcontainers shares
/// (Milestone 6 part 0): Seq and the Aspire dashboard ran on :latest for five milestones because
/// <see cref="ComposeImagesMatchTestImagesTests"/> only looks at the anchors the tests use. Every
/// service's image must be an alias of an x-images anchor, and every anchor must name an explicit
/// tag other than latest and, since the 2026-11 maintenance step, the digest it resolved to
/// (tag@sha256:..., which Renovate keeps current; docs/architecture.md section 17).
/// </summary>
public partial class ComposeImagesAreAllPinnedTests
{
    [Fact]
    public void EveryServiceImage_IsAnXImagesAnchor()
    {
        var lines = ComposeLines();
        var anchors = XImageAnchors(lines);
        var images = ServiceImageLines(lines);

        Assert.NotEmpty(images);
        Assert.All(images, image =>
        {
            var alias = AliasPattern().Match(image.Value);
            Assert.True(alias.Success, $"Service {image.Service} uses '{image.Value}' directly; define it once under x-images and use the anchor.");
            Assert.True(anchors.ContainsKey(alias.Groups[1].Value), $"Service {image.Service} uses *{alias.Groups[1].Value}, which isn't an x-images anchor.");
        });
    }

    [Fact]
    public void EveryXImagesAnchor_HasAnExplicitTag_ThatIsNotLatest_AndItsDigest()
    {
        var anchors = XImageAnchors(ComposeLines());

        Assert.Contains("seq-image", anchors.Keys);
        Assert.Contains("aspire-dashboard-image", anchors.Keys);
        Assert.All(anchors, anchor => Assert.True(IsPinned(anchor.Value), $"x-images anchor &{anchor.Key} is '{anchor.Value}': pin it as <image>:<version>@sha256:<digest>."));
    }

    private const string Digest = "@sha256:76f6ecdf9f742442f5b7e31eb9b94084b952af0575049d5c1e9d9101a6c8100f";

    [Theory]
    [InlineData("datalust/seq:2026.1.17526" + Digest, true)]
    [InlineData("mcr.microsoft.com/mssql/server:2022-CU27-GDR2-ubuntu-22.04" + Digest, true)]
    [InlineData("localhost:5000/team/image:1.2.3" + Digest, true)]
    [InlineData("datalust/seq:2026.1.17526", false)]
    [InlineData("datalust/seq" + Digest, false)]
    [InlineData("datalust/seq:2026.1.17526@sha256:76f6ecdf", false)]
    [InlineData("datalust/seq:latest" + Digest, false)]
    [InlineData("datalust/seq:latest", false)]
    [InlineData("datalust/seq", false)]
    [InlineData("localhost:5000/team/image", false)]
    [InlineData("mcr.microsoft.com/dotnet/aspire-dashboard:LATEST", false)]
    public void IsPinned_RequiresATagOtherThanLatest_AndAFullDigest(string image, bool expected) =>
        Assert.Equal(expected, IsPinned(image));

    /// <summary>A tag after the last path segment's colon (a registry port doesn't count), not
    /// "latest", followed by a full sha256 digest. The tag says which release it is (and is what
    /// Renovate compares); the digest makes the pull immutable. Neither alone is enough.</summary>
    private static bool IsPinned(string image)
    {
        var at = image.IndexOf('@');
        if (at < 0 || !DigestPattern().IsMatch(image[(at + 1)..]))
        {
            return false;
        }

        var reference = image[..at];
        var lastSegment = reference[(reference.LastIndexOf('/') + 1)..];
        var colon = lastSegment.IndexOf(':');
        return colon > 0
            && colon < lastSegment.Length - 1
            && !string.Equals(lastSegment[(colon + 1)..], "latest", StringComparison.OrdinalIgnoreCase);
    }

    private static string[] ComposeLines()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "build-all.sh")))
        {
            directory = directory.Parent;
        }

        var root = directory?.FullName ?? throw new InvalidOperationException("Repo root (build-all.sh) not found.");
        return File.ReadAllLines(Path.Combine(root, "infra", "docker-compose.yml"));
    }

    /// <summary>"  key: &amp;anchor image" lines under the top-level x-images block.</summary>
    private static Dictionary<string, string> XImageAnchors(string[] lines)
    {
        var start = Array.IndexOf(lines, "x-images:");
        Assert.True(start >= 0, "docker-compose.yml has no x-images block.");
        return lines.Skip(start + 1)
            .TakeWhile(line => line.Length == 0 || line.StartsWith(' '))
            .Select(line => AnchorPattern().Match(line))
            .Where(match => match.Success)
            .ToDictionary(match => match.Groups[1].Value, match => match.Groups[2].Value);
    }

    /// <summary>Every "    image: ..." line under services:, with the service it belongs to.</summary>
    private static List<(string Service, string Value)> ServiceImageLines(string[] lines)
    {
        var images = new List<(string, string)>();
        var inServices = false;
        string? service = null;
        foreach (var line in lines)
        {
            if (!line.StartsWith(' ') && line.Length > 0 && !line.StartsWith('#'))
            {
                inServices = line == "services:";
                continue;
            }

            if (!inServices)
            {
                continue;
            }

            if (ServicePattern().Match(line) is { Success: true } name)
            {
                service = name.Groups[1].Value;
            }
            else if (ImagePattern().Match(line) is { Success: true } image)
            {
                images.Add((service ?? "?", image.Groups[1].Value.Trim()));
            }
        }

        return images;
    }

    [GeneratedRegex(@"^\s+[\w-]+:\s+&([\w-]+)\s+(\S+)\s*$")]
    private static partial Regex AnchorPattern();

    [GeneratedRegex(@"^sha256:[0-9a-f]{64}$")]
    private static partial Regex DigestPattern();

    [GeneratedRegex(@"^\*([\w-]+)$")]
    private static partial Regex AliasPattern();

    [GeneratedRegex(@"^  ([\w-]+):\s*$")]
    private static partial Regex ServicePattern();

    [GeneratedRegex(@"^    image:\s*(.+)$")]
    private static partial Regex ImagePattern();
}
