using System.Text.RegularExpressions;
using MeshLoom.Testing;

namespace Storefront.Web.Tests;

/// <summary>
/// Third-party scripts and stylesheets come from a CDN, so they get the same treatment as
/// container images (ComposeImagesMatchTestImagesTests): pinned to an exact version, never a
/// floating one, and with a Subresource Integrity hash, so a changed or compromised file is
/// refused by the browser instead of run. Fails for any external &lt;script&gt; or stylesheet
/// &lt;link&gt; in the Storefront's views that breaks that, and if the template's local copies
/// (wwwroot/lib) come back, so there is one source.
/// </summary>
public sealed partial class LayoutPinningTests
{
    private static readonly string WebRoot = Path.Combine(RepoRoot.Path, "services", "storefront-web", "src", "Storefront.Web");

    public static TheoryData<string> Views()
    {
        var data = new TheoryData<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(WebRoot, "Views"), "*.cshtml", SearchOption.AllDirectories))
        {
            data.Add(Path.GetRelativePath(WebRoot, file));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Views))]
    public void EveryExternalAsset_IsPinnedToAnExactVersion_WithIntegrity(string view)
    {
        var violations = Violations(File.ReadAllText(Path.Combine(WebRoot, view)));

        Assert.True(violations.Count == 0, $"{view}:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void TheLayout_LoadsVueAndBootstrap_FromTheCdn()
    {
        var layout = File.ReadAllText(Path.Combine(WebRoot, "Views", "Shared", "_Layout.cshtml"));
        var assets = ExternalAssets(layout).Select(a => a.Url).ToList();

        Assert.Contains(assets, url => url.Contains("/vue@3.", StringComparison.Ordinal) && url.EndsWith("vue.global.prod.js", StringComparison.Ordinal));
        Assert.Contains(assets, url => url.Contains("/bootstrap@5.", StringComparison.Ordinal) && url.EndsWith("bootstrap.min.css", StringComparison.Ordinal));
        Assert.Contains(assets, url => url.Contains("/bootstrap@5.", StringComparison.Ordinal) && url.EndsWith("bootstrap.bundle.min.js", StringComparison.Ordinal));
    }

    [Fact]
    public void TheTemplatesLocalLibraryCopies_AreGone()
    {
        Assert.False(Directory.Exists(Path.Combine(WebRoot, "wwwroot", "lib")), "wwwroot/lib is back: the CDN is the one source of Vue and Bootstrap.");
        foreach (var view in Directory.EnumerateFiles(Path.Combine(WebRoot, "Views"), "*.cshtml", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain("~/lib/", File.ReadAllText(view));
        }
    }

    /// <summary>The check itself: it must catch each way a reference can go wrong.</summary>
    [Theory]
    [InlineData("""<script src="https://cdn.jsdelivr.net/npm/vue@3/dist/vue.global.prod.js" integrity="sha384-abc" crossorigin="anonymous"></script>""", "exact version")]
    [InlineData("""<script src="https://cdn.jsdelivr.net/npm/vue@latest/dist/vue.global.prod.js" integrity="sha384-abc" crossorigin="anonymous"></script>""", "exact version")]
    [InlineData("""<script src="https://cdn.jsdelivr.net/npm/vue/dist/vue.global.prod.js" integrity="sha384-abc" crossorigin="anonymous"></script>""", "exact version")]
    [InlineData("""<script src="https://cdn.jsdelivr.net/npm/vue@3.5.43/dist/vue.global.prod.js" crossorigin="anonymous"></script>""", "integrity")]
    [InlineData("""<link rel="stylesheet" href="https://cdn.jsdelivr.net/npm/bootstrap@5.3.8/dist/css/bootstrap.min.css" integrity="sha384-abc" />""", "crossorigin")]
    [InlineData("""<script src="https://unpkg.example.com/vue@3.5.43/vue.js" integrity="sha384-abc" crossorigin="anonymous"></script>""", "CDN")]
    [InlineData("""<link href="//cdn.jsdelivr.net/npm/bootstrap@5.3/dist/css/bootstrap.min.css" rel="stylesheet" integrity="sha384-abc" crossorigin="anonymous">""", "exact version")]
    public void TheCheck_CatchesEachViolation(string markup, string expected)
    {
        Assert.Contains(Violations(markup), v => v.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void TheCheck_AcceptsAPinnedReference_AndIgnoresLocalOnes()
    {
        const string markup = """
            <link rel="stylesheet" href="https://cdn.jsdelivr.net/npm/bootstrap@5.3.8/dist/css/bootstrap.min.css"
                  integrity="sha384-sRIl4kxILFvY47J16cr9ZwB07vP4J8+LH7qKQnuqkuIAvNWLzeN8tE5YBujZqJLB" crossorigin="anonymous" />
            <script src="https://cdnjs.cloudflare.com/ajax/libs/vue/3.5.43/vue.global.prod.min.js" integrity="sha512-abc==" crossorigin="anonymous"></script>
            <script src="~/js/cart.js" asp-append-version="true"></script>
            <link rel="stylesheet" href="~/css/site.css" />
            """;

        Assert.Empty(Violations(markup));
    }

    private static List<string> Violations(string markup)
    {
        var violations = new List<string>();
        foreach (var (tag, url) in ExternalAssets(markup))
        {
            var uri = new Uri(url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url : url);
            if (uri.Host is not ("cdn.jsdelivr.net" or "cdnjs.cloudflare.com"))
            {
                violations.Add($"{url}: not from an allowed CDN (cdn.jsdelivr.net, cdnjs.cloudflare.com)");
            }

            // jsdelivr: /npm/<package>@<x.y.z>/...; cdnjs: /ajax/libs/<package>/<x.y.z>/...
            if (!ExactVersion().IsMatch(uri.AbsolutePath))
            {
                violations.Add($"{url}: not pinned to an exact version (x.y.z)");
            }

            if (!Integrity().IsMatch(tag))
            {
                violations.Add($"{url}: no integrity (sha256/384/512) attribute");
            }

            if (!CrossOriginAnonymous().IsMatch(tag))
            {
                violations.Add($"{url}: no crossorigin=\"anonymous\" attribute");
            }
        }

        return violations;
    }

    /// <summary>Every &lt;script src&gt; and &lt;link href&gt; (stylesheets and anything else a
    /// link can load) pointing off-site.</summary>
    private static IEnumerable<(string Tag, string Url)> ExternalAssets(string markup)
    {
        foreach (Match tag in AssetTag().Matches(markup))
        {
            var url = tag.Groups["url"].Value;
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("//", StringComparison.Ordinal))
            {
                yield return (tag.Value, url);
            }
        }
    }

    [GeneratedRegex("""<(?:script|link)\b[^>]*?\b(?:src|href)\s*=\s*["'](?<url>[^"']+)["'][^>]*>""", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AssetTag();

    [GeneratedRegex(@"(?:@|/)\d+\.\d+\.\d+/")]
    private static partial Regex ExactVersion();

    [GeneratedRegex("""\bintegrity\s*=\s*["']sha(?:256|384|512)-[A-Za-z0-9+/=]+["']""", RegexOptions.IgnoreCase)]
    private static partial Regex Integrity();

    [GeneratedRegex("""\bcrossorigin\s*=\s*["']anonymous["']""", RegexOptions.IgnoreCase)]
    private static partial Regex CrossOriginAnonymous();
}
