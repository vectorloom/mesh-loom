using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Trace;
using Serilog.Core;
using Serilog.Events;

namespace BuildingBlocks.Observability.Tests;

/// <summary>
/// A minimal ASP.NET Core host on TestServer with <see cref="ObservabilityExtensions.AddObservability"/>
/// and an in-memory span exporter, so tests see exactly what an exporter would get (after the
/// hygiene and background-span processors). Endpoints: /call (an outgoing HttpClient call to a
/// stub downstream), /log (one log line), /health and /health/ready (whose check calls the stub's
/// /health).
/// </summary>
public sealed class ObservedApp : IAsyncDisposable
{
    public const string ServiceName = "Observability.Tests";

    private readonly List<Activity> _exported;

    private ObservedApp(WebApplication app, StubDownstream downstream, CapturedLogs logs, List<Activity> exported)
    {
        _exported = exported;
        App = app;
        Downstream = downstream;
        Logs = logs;
    }

    public WebApplication App { get; }

    public StubDownstream Downstream { get; }

    public CapturedLogs Logs { get; }

    public HttpClient Client => App.GetTestClient();

    /// <summary>Spans the exporter received so far (a copy). The in-memory exporter appends
    /// without a lock, so a copy that races an append is retried.</summary>
    public IReadOnlyList<Activity> Exported
    {
        get
        {
            while (true)
            {
                try
                {
                    return _exported.ToArray();
                }
                catch (ArgumentException)
                {
                }
            }
        }
    }

    public static async Task<ObservedApp> StartAsync(
        IDictionary<string, string?>? settings = null,
        Action<WebApplication>? map = null,
        Action<IServiceCollection>? services = null,
        Action<ObservabilityOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(settings ?? new Dictionary<string, string?>());

        var downstream = await StubDownstream.StartAsync();
        var logs = new CapturedLogs();
        var exported = new List<Activity>();

        builder.AddObservability(ServiceName, o =>
        {
            configure?.Invoke(o);
            o.ConfigureTracing = tracing => tracing.AddInMemoryExporter(exported);
        });
        builder.Services.AddSingleton<ILogEventSink>(logs);
        // A real socket handler: .NET creates the client span and injects traceparent in its
        // DiagnosticsHandler, which a stub primary handler would replace.
        builder.Services.AddHttpClient("downstream", http => http.BaseAddress = downstream.BaseAddress);
        builder.Services.AddHealthChecks().AddCheck<DownstreamHealthCheck>("downstream", tags: ["ready"]);
        services?.Invoke(builder.Services);

        var app = builder.Build();
        app.MapGet("/call", async (IHttpClientFactory factory) =>
        {
            using var response = await factory.CreateClient("downstream").GetAsync("v1/things?customerId=c-1");
            return Results.StatusCode((int)response.StatusCode);
        });
        app.MapGet("/log", (ILogger<ObservedApp> logger) =>
        {
            logger.LogInformation("Inside the request for {Thing}.", "thing-1");
            return Results.Ok(new { TraceId = Activity.Current!.TraceId.ToHexString(), SpanId = Activity.Current.SpanId.ToHexString() });
        });
        app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });
        map?.Invoke(app);

        await app.StartAsync();
        return new ObservedApp(app, downstream, logs, exported);
    }

    /// <summary>Waits until <paramref name="condition"/> holds for the exported spans (spans end,
    /// and are exported, slightly after the response is sent).</summary>
    public async Task<IReadOnlyList<Activity>> WaitForSpansAsync(Func<IReadOnlyList<Activity>, bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (true)
        {
            var spans = Exported;
            if (condition(spans) || DateTime.UtcNow > deadline)
            {
                return spans;
            }

            await Task.Delay(25);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
        await Downstream.DisposeAsync();
    }

    private sealed class DownstreamHealthCheck(IHttpClientFactory factory) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            using var response = await factory.CreateClient("downstream").GetAsync("health", cancellationToken);
            return response.IsSuccessStatusCode ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy();
        }
    }
}

/// <summary>The downstream API, a real Kestrel server on a free loopback port: answers 200 and
/// records each request's path and headers.</summary>
public sealed class StubDownstream : IAsyncDisposable
{
    private readonly ConcurrentQueue<(string Path, IReadOnlyDictionary<string, string> Headers)> _requests = new();
    private WebApplication _server = null!;

    public Uri BaseAddress { get; private set; } = null!;

    public IReadOnlyList<(string Path, IReadOnlyDictionary<string, string> Headers)> Requests => _requests.ToList();

    public static async Task<StubDownstream> StartAsync()
    {
        var stub = new StubDownstream();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        stub._server = builder.Build();
        stub._server.Run(context =>
        {
            stub._requests.Enqueue((context.Request.Path + context.Request.QueryString, context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase)));
            return Task.CompletedTask;
        });
        await stub._server.StartAsync();
        stub.BaseAddress = new Uri(stub._server.Urls.First().TrimEnd('/') + "/");
        return stub;
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();
}

/// <summary>Every Serilog event the host writes (registered as a DI sink, which ReadFrom.Services picks up).</summary>
public sealed class CapturedLogs : ILogEventSink
{
    private readonly ConcurrentQueue<LogEvent> _events = new();

    public IReadOnlyList<LogEvent> Events => _events.ToList();

    public void Emit(LogEvent logEvent) => _events.Enqueue(logEvent);
}
