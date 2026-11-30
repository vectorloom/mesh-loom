using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using MeshLoom.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using OpenTelemetry.Trace;
using Serilog.Core;

namespace Gateway.Tests;

/// <summary>
/// The gateway (its real Program) on TestServer, proxying to a <see cref="StubBackend"/>. Test
/// signing key and limits; every Serilog event in <see cref="Logs"/> and every span in
/// <see cref="Spans"/> (in-memory exporter), for the hygiene and trace assertions.
/// </summary>
public sealed class GatewayApp : WebApplicationFactory<Program>
{
    public const string Issuer = "mesh-loom-orders-api";
    public const string Audience = "mesh-loom-partners";

    /// <summary>Generated per run, like Orders.Api's tests: nothing is committed.</summary>
    public static readonly string SigningKey = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    /// <summary>A stand-in for the real internal key, to prove it never travels or gets logged.</summary>
    public const string InternalApiKey = "gateway-tests-internal-key-3f9a1c";

    private readonly Dictionary<string, string?> _settings;
    private readonly List<Activity> _spans = [];

    private GatewayApp(StubBackend backend, IDictionary<string, string?>? settings)
    {
        Backend = backend;
        _settings = new Dictionary<string, string?>
        {
            ["PartnerAuth:SigningKey"] = SigningKey,
            ["ReverseProxy:Clusters:orders-api:Destinations:primary:Address"] = backend.Address,
            ["Seq:ServerUrl"] = "http://127.0.0.1:1",
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            _settings[key] = value;
        }
    }

    public StubBackend Backend { get; }

    public LogEventCapture Logs { get; } = new();

    public IReadOnlyList<Activity> Spans
    {
        get
        {
            // The in-memory exporter adds from whichever thread ends a span, without a lock; a copy
            // that races an add is simply taken again.
            while (true)
            {
                try
                {
                    return _spans.ToList();
                }
                catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
                {
                }
            }
        }
    }

    public static async Task<GatewayApp> StartAsync(IDictionary<string, string?>? settings = null)
    {
        var app = new GatewayApp(await StubBackend.StartAsync(), settings);
        _ = app.Server; // Build and start now, so the first request isn't the one that pays for it.
        return app;
    }

    /// <summary>A client of the gateway carrying a token for <paramref name="clientId"/>.</summary>
    public HttpClient CreatePartnerClient(string clientId = "partner-a")
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(clientId));
        return client;
    }

    /// <summary>A token as Orders.Api's PartnerTokenService writes one, or deliberately not.</summary>
    public static string Token(
        string? clientId = "partner-a",
        string? scope = "partner.orders",
        DateTime? expires = null,
        string? signingKey = null,
        string issuer = Issuer,
        string audience = Audience)
    {
        var claims = new List<Claim>();
        if (clientId is not null)
        {
            claims.Add(new Claim("client_id", clientId));
        }

        if (scope is not null)
        {
            claims.Add(new Claim("scope", scope));
        }

        var expiry = expires ?? DateTime.UtcNow.AddMinutes(30);
        var jwt = new JwtSecurityToken(
            issuer,
            audience,
            claims,
            notBefore: expiry.AddMinutes(-60),
            expires: expiry,
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey ?? SigningKey)), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }

    /// <summary>Waits for the exported spans to satisfy <paramref name="condition"/> (a server span
    /// ends after its response has been sent), or returns what there is after 5 s.</summary>
    public async Task<IReadOnlyList<Activity>> WaitForSpansAsync(Func<IReadOnlyList<Activity>, bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition(Spans) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        return Spans;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await Backend.DisposeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        // UseSetting as well: AddObservability reads Observability:AcceptIncomingTraceContext while
        // services are being registered, before ConfigureAppConfiguration's overrides apply (at
        // Build()). Settings passed this way are in builder.Configuration from the start, as
        // compose's environment variables are.
        foreach (var (key, value) in _settings)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(_settings));
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<ILogEventSink>(Logs);
            services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddInMemoryExporter(_spans));
        });
    }
}
