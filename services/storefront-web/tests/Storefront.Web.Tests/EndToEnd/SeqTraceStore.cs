using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MeshLoom.Testing;

namespace Storefront.Web.Tests.EndToEnd;

/// <summary>One event from Seq: a span (it has a span id and a start) or a log line.</summary>
/// <param name="Service">The span's resource service.name, or the log line's Service property.</param>
/// <param name="Name">The span's name, or the log line's rendered message.</param>
/// <param name="Text">Everything the event carries, flattened, for the secret scans.</param>
public sealed record SeqEvent(
    string? Service,
    string Name,
    string? TraceId,
    string? SpanId,
    string? ParentId,
    string? Kind,
    bool IsSpan,
    IReadOnlyDictionary<string, string> Attributes,
    string Text);

/// <summary>
/// Whether a trace read from Seq is whole: its root (parented by the caller's own span id) is
/// there and every other span's parent is too. Spans arrive in batches per service, seconds apart
/// (the Storefront's HTTP client spans can land after the whole saga's), so the E2E waits on this
/// as well as asserting it: a parent that hasn't arrived yet looks exactly like an orphan.
/// </summary>
public static class TraceShape
{
    /// <summary>Spans with no parent, or whose parent is neither in the trace nor <paramref name="rootParentId"/>.</summary>
    public static List<SeqEvent> Orphans(IEnumerable<SeqEvent> events, string rootParentId)
    {
        var spans = events.Where(e => e.IsSpan).ToList();
        var ids = spans.Select(s => s.SpanId).ToHashSet();
        return spans.Where(s => s.ParentId is null || (!ids.Contains(s.ParentId) && s.ParentId != rootParentId)).ToList();
    }

    public static bool IsWhole(IEnumerable<SeqEvent> events, string rootParentId)
    {
        var list = events as IReadOnlyCollection<SeqEvent> ?? events.ToList();
        return list.Any(e => e.IsSpan && e.ParentId == rootParentId) && Orphans(list, rootParentId).Count == 0;
    }
}

/// <summary>
/// The trace store the E2E proof queries (docs/architecture.md section 2d): Seq's events API,
/// signed in as admin with SEQ_ADMIN_PASSWORD from infra/.env (MESHLOOM_E2E_SEQ_URL overrides the
/// published port). Spans arrive through the OpenTelemetry Collector, log lines through each
/// service's Serilog sink.
/// </summary>
public sealed class SeqTraceStore : IDisposable
{
    private readonly HttpClient _http;

    private SeqTraceStore(HttpClient http) => _http = http;

    public static async Task<SeqTraceStore> SignInAsync()
    {
        var http = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() })
        {
            BaseAddress = new Uri(Environment.GetEnvironmentVariable("MESHLOOM_E2E_SEQ_URL") ?? "http://localhost:8080"),
        };
        using var login = await http.PostAsJsonAsync("/api/users/login", new { Username = "admin", Password = E2ESecrets.Get("SEQ_ADMIN_PASSWORD") });
        Assert.True(login.IsSuccessStatusCode, $"Seq sign-in: {(int)login.StatusCode} {await login.Content.ReadAsStringAsync()}");
        return new SeqTraceStore(http);
    }

    /// <summary>Every event matching a Seq filter (most recent first, up to 5000).</summary>
    public async Task<List<SeqEvent>> QueryAsync(string filter)
    {
        var url = $"/api/events?count=5000&render=true&filter={Uri.EscapeDataString(filter)}";
        var events = await _http.GetFromJsonAsync<JsonElement>(url);
        return events.EnumerateArray().Select(Parse).ToList();
    }

    /// <summary>Polls <paramref name="filter"/> until <paramref name="done"/> holds for its
    /// events or <paramref name="timeout"/> passes; spans arrive in batches, seconds late.</summary>
    public async Task<List<SeqEvent>> WaitForAsync(string filter, Func<List<SeqEvent>, bool> done, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var events = await QueryAsync(filter);
            if (done(events) || DateTime.UtcNow > deadline)
            {
                return events;
            }

            await Task.Delay(TimeSpan.FromSeconds(2));
        }
    }

    public void Dispose() => _http.Dispose();

    private static SeqEvent Parse(JsonElement e)
    {
        var attributes = new Dictionary<string, string>();
        if (e.TryGetProperty("Properties", out var properties))
        {
            foreach (var property in properties.EnumerateArray())
            {
                Flatten(property.GetProperty("Name").GetString()!, property.GetProperty("Value"), attributes);
            }
        }

        var resource = new Dictionary<string, string>();
        if (e.TryGetProperty("Resource", out var resourceArray) && resourceArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var property in resourceArray.EnumerateArray())
            {
                Flatten(property.GetProperty("Name").GetString()!, property.GetProperty("Value"), resource);
            }
        }

        var isSpan = Str(e, "SpanId") is not null && Str(e, "Start") is not null;
        var name = Str(e, "RenderedMessage") ?? string.Empty;
        var service = isSpan
            ? resource.GetValueOrDefault("service.name")
            : attributes.GetValueOrDefault("Service");
        var exception = Str(e, "Exception");
        var text = string.Join("\n", new[] { name, exception }.Concat(attributes.Select(a => $"{a.Key}={a.Value}")).Where(t => t is not null));
        return new SeqEvent(service, name, Str(e, "TraceId"), Str(e, "SpanId"), Str(e, "ParentId"), Str(e, "SpanKind"), isSpan, attributes, text);
    }

    private static void Flatten(string prefix, JsonElement value, Dictionary<string, string> into)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var child in value.EnumerateObject())
            {
                Flatten($"{prefix}.{child.Name}", child.Value, into);
            }
        }
        else
        {
            into[prefix] = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
