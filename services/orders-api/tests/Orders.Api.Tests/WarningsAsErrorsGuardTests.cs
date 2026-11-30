using System.Xml.Linq;

namespace Orders.Api.Tests;

/// <summary>
/// Milestone 7 part 0: every project in the repo, tests included, builds with warnings as errors,
/// and the only warnings exempted are NuGet's vulnerability-audit ones (NU1901-NU1904), so that an
/// advisory published against a package we already use doesn't turn unrelated pull requests red
/// (Renovate and Dependabot handle those). These guards fail if the root Directory.Build.props
/// stops saying so, if anything else is exempted there, or if a project or a nested
/// Directory.Build.props opts out. Lives next to the image-pin guards (docs/architecture.md
/// sections 17 and 19).
/// </summary>
public class WarningsAsErrorsGuardTests
{
    private static readonly string[] NuGetAuditWarnings = ["NU1901", "NU1902", "NU1903", "NU1904"];

    [Fact]
    public void RootProps_TreatWarningsAsErrors()
    {
        var values = Properties(RootProps(), "TreatWarningsAsErrors").ToList();

        Assert.Equal(["true"], values);
    }

    [Fact]
    public void RootProps_ExemptOnlyTheNuGetAuditWarnings()
    {
        var entries = Properties(RootProps(), "WarningsNotAsErrors")
            .SelectMany(value => value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(entry => entry != "$(WarningsNotAsErrors)")
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(NuGetAuditWarnings, entries);
    }

    [Fact]
    public void NoProject_OverridesTheWarningsSettings()
    {
        var offenders = ProjectFiles()
            .SelectMany(path => new[] { "TreatWarningsAsErrors", "WarningsNotAsErrors", "CodeAnalysisTreatWarningsAsErrors" }
                .Where(name => Properties(XDocument.Load(path), name).Any())
                .Select(name => $"{Relative(path)} sets {name}"))
            .ToList();

        Assert.Empty(offenders);
    }

    [Fact]
    public void EveryNestedDirectoryBuildProps_ImportsTheRootOne()
    {
        // MSBuild stops at the first Directory.Build.props it finds walking up from a project, so a
        // nested one that doesn't import its parent silently drops the root settings.
        var nested = Directory.GetFiles(Path.Combine(RepoRoot(), "services"), "Directory.Build.props", SearchOption.AllDirectories)
            .Where(IsSource)
            .Where(path => !File.ReadAllText(path).Contains("GetPathOfFileAbove('Directory.Build.props'", StringComparison.Ordinal))
            .Select(Relative)
            .ToList();

        Assert.Empty(nested);
    }

    private static XDocument RootProps() => XDocument.Load(Path.Combine(RepoRoot(), "Directory.Build.props"));

    private static IEnumerable<string> Properties(XDocument document, string name) =>
        document.Descendants()
            .Where(element => element.Name.LocalName == name && element.Parent?.Name.LocalName == "PropertyGroup")
            .Select(element => element.Value.Trim());

    private static IEnumerable<string> ProjectFiles() =>
        Directory.GetFiles(Path.Combine(RepoRoot(), "services"), "*.csproj", SearchOption.AllDirectories).Where(IsSource);

    private static bool IsSource(string path) =>
        !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal);

    private static string Relative(string path) => Path.GetRelativePath(RepoRoot(), path).Replace('\\', '/');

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
