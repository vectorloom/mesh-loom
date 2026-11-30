using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gateway.Tests;

/// <summary>What the stub backend received: everything a test asserts the gateway forwarded or
/// withheld.</summary>
public sealed record ReceivedRequest(string Method, string Path, string Query, IReadOnlyDictionary<string, string> Headers, string Body);

/// <summary>
/// A stand-in for Orders.Api on a real Kestrel port (127.0.0.1, random), recording every request it
/// gets. It answers like Orders.Api's partner routes: a token from /connect/token, a 201 with a
/// relative Location (or an absolute one on its own host, <see cref="AbsoluteLocation"/>) for POST
/// /v1/orders, 200 for the reads and /health, and 200 "reached the backend" for anything else, so a
/// request that should have been stopped at the edge is visible here.
/// </summary>
public sealed class StubBackend : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<ReceivedRequest> _requests = new();

    private StubBackend(WebApplication app) => _app = app;

    public string Address { get; private set; } = string.Empty;

    /// <summary>Every request except /health (which the readiness check polls).</summary>
    public IReadOnlyList<ReceivedRequest> Requests => _requests.Where(r => r.Path != "/health").ToList();

    /// <summary>Answer POST /v1/orders with an absolute Location on this host instead of a relative one.</summary>
    public bool AbsoluteLocation { get; set; }

    /// <summary>Hold every /v1/orders response this long (the gateway timeout test).</summary>
    public TimeSpan Delay { get; set; }

    public static async Task<StubBackend> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var stub = new StubBackend(app);
        app.Run(stub.HandleAsync);
        await app.StartAsync();
        stub.Address = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.Single();
        return stub;
    }

    public void Clear() => _requests.Clear();

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        using var reader = new StreamReader(request.Body);
        var body = await reader.ReadToEndAsync();
        _requests.Enqueue(new ReceivedRequest(
            request.Method,
            request.Path.Value ?? string.Empty,
            request.QueryString.Value ?? string.Empty,
            request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase),
            body));

        if (request.Path.StartsWithSegments("/v1/orders") && Delay > TimeSpan.Zero)
        {
            await Task.Delay(Delay, context.RequestAborted);
        }

        switch (request.Method, request.Path.Value)
        {
            case ("POST", "/connect/token"):
                await context.Response.WriteAsJsonAsync(new { access_token = "stub-issued-token", token_type = "Bearer", expires_in = 1800 });
                return;
            case ("POST", "/v1/orders"):
                var orderId = Guid.NewGuid();
                context.Response.StatusCode = StatusCodes.Status201Created;
                context.Response.Headers.Location = AbsoluteLocation ? $"{Address}/v1/orders/{orderId}" : $"/v1/orders/{orderId}";
                await context.Response.WriteAsJsonAsync(new { orderId, status = "Pending" });
                return;
            default:
                await context.Response.WriteAsync("reached the backend");
                return;
        }
    }
}
