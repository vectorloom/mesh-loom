using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Storefront.Web.Downstream;
using Storefront.Web.Identity;

namespace Storefront.Web.Tests.Support;

/// <summary>
/// Hosts the real Storefront (WebApplicationFactory&lt;Program&gt;) with both downstream APIs
/// faked by stub handlers behind the real typed clients and resilience pipeline, the Identity
/// store on EF Core's in-memory provider, and every log line captured. No containers needed.
/// One factory per test class (xUnit class fixture), so fakes and the circuit breaker don't leak
/// between classes.
/// </summary>
public sealed class StorefrontFactory : WebApplicationFactory<Program>
{
    private readonly string _database = $"storefront-identity-{Guid.NewGuid():N}";

    public FakeInventoryApi Inventory { get; } = new();

    public FakeOrdersApi Orders { get; }

    public StorefrontFactory()
    {
        // Milestone 6b: like Orders.Api, the fake checks every price against Inventory.Api's.
        Orders = new FakeOrdersApi { PriceSource = Inventory };
    }

    public CapturingLoggerProvider Logs { get; } = new();

    public TestTimeProvider Time { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:StorefrontIdentity"] = "in-memory (replaced below)",
            ["InventoryApi:BaseUrl"] = "http://inventory.test",
            ["OrdersApi:BaseUrl"] = "http://orders.test",
            ["OrdersApi:ClientSecret"] = FakeOrdersApi.ClientSecret,
            ["Seq:ServerUrl"] = "http://127.0.0.1:1",
            // Short timeouts and fast retries, so the timeout and 5xx tests are quick; a breaker
            // that needs many calls, so it never opens in the middle of a test class.
            ["DownstreamHttp:Resilience:AttemptTimeout:Timeout"] = "00:00:01",
            ["DownstreamHttp:Resilience:TotalRequestTimeout:Timeout"] = "00:00:03",
            ["DownstreamHttp:Resilience:Retry:Delay"] = "00:00:00.010",
            ["DownstreamHttp:Resilience:Retry:MaxRetryAttempts"] = "1",
            ["DownstreamHttp:Resilience:CircuitBreaker:MinimumThroughput"] = "1000",
            ["DownstreamHttp:Resilience:CircuitBreaker:SamplingDuration"] = "00:00:03",
            // Milestone 7: the Orders clients' own (longer) timeouts, shortened the same way.
            ["OrdersApi:Resilience:AttemptTimeout:Timeout"] = "00:00:01",
            ["OrdersApi:Resilience:TotalRequestTimeout:Timeout"] = "00:00:03",
            ["OrdersApi:Resilience:CircuitBreaker:SamplingDuration"] = "00:00:03",
        }));

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<DbContextOptions<StorefrontIdentityDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<StorefrontIdentityDbContext>>();
            services.AddDbContext<StorefrontIdentityDbContext>(options => options.UseInMemoryDatabase(_database));

            services.AddHttpClient<InventoryApiClient>().ConfigurePrimaryHttpMessageHandler(() => Inventory);
            services.AddHttpClient<OrdersApiClient>().ConfigurePrimaryHttpMessageHandler(() => Orders);
            services.AddHttpClient<PartnerTokenClient>().ConfigurePrimaryHttpMessageHandler(() => Orders);
            services.AddHttpClient(BuildingBlocks.Messaging.Workers.DownstreamApiHealthCheck.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new HostRouter(Inventory, Orders));

            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Time);
            services.AddSingleton<Serilog.Core.ILogEventSink>(Logs);
        });
    }

    /// <summary>The Identity user id (the CustomerId on orders) of a registered email.</summary>
    public async Task<string> UserIdAsync(string email)
    {
        using var scope = Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<Microsoft.AspNetCore.Identity.IdentityUser>>();
        return (await users.FindByEmailAsync(email))!.Id;
    }

    /// <summary>A browser-like client: keeps cookies, doesn't follow redirects.</summary>
    public StoreBrowser Browser() =>
        new(CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true, AllowAutoRedirect = false }));

    /// <summary>Routes the health checks' plain client to the fake that owns the host.</summary>
    private sealed class HostRouter(FakeInventoryApi inventory, FakeOrdersApi orders) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var target = request.RequestUri!.Host == "inventory.test" ? (HttpMessageInvoker)new HttpMessageInvoker(inventory, false) : new HttpMessageInvoker(orders, false);
            return target.SendAsync(request, cancellationToken);
        }
    }
}

/// <summary>A clock the token tests can move.</summary>
public sealed class TestTimeProvider : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public sealed record CapturedLog(string Level, string Message, string? Exception, string Properties);

/// <summary>Every log event the host writes, through Serilog (registered as a DI sink, which the
/// host's ReadFrom.Services picks up): the rendered message, the exception and every property
/// value, for the token-hygiene tests.</summary>
public sealed class CapturingLoggerProvider : Serilog.Core.ILogEventSink
{
    private readonly ConcurrentQueue<CapturedLog> _entries = new();

    public IReadOnlyList<CapturedLog> Entries => _entries.ToList();

    public void Emit(Serilog.Events.LogEvent logEvent) =>
        _entries.Enqueue(new CapturedLog(
            logEvent.Level.ToString(),
            logEvent.RenderMessage(),
            logEvent.Exception?.ToString(),
            string.Join("; ", logEvent.Properties.Select(p => $"{p.Key}={p.Value}"))));
}

/// <summary>Drives the Storefront like a browser: cookies, the antiforgery token from a page, and
/// the /api calls the Vue code makes.</summary>
public sealed partial class StoreBrowser(HttpClient http) : IDisposable
{
    public HttpClient Http { get; } = http;

    /// <summary>The token the layout renders for the Vue code (meta csrf-token).</summary>
    public async Task<string> CsrfTokenAsync()
    {
        var page = await Http.GetStringAsync("/Account/Login");
        return MetaToken().Match(page).Groups[1].Value;
    }

    /// <summary>Registers (which signs in) and returns the email.</summary>
    public async Task<string> RegisterAsync(string? email = null)
    {
        email ??= $"customer-{Guid.NewGuid():N}@example.test";
        var page = await Http.GetStringAsync("/Account/Register");
        var token = FormToken().Match(page).Groups[1].Value;
        var response = await Http.PostAsync("/Account/Register", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Email"] = email,
            ["Password"] = "passw0rd1",
            ["ConfirmPassword"] = "passw0rd1",
            ["__RequestVerificationToken"] = token,
        }));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return email;
    }

    /// <summary>What the checkout page's Vue code does when it loads (Milestone 6b part 5): GET
    /// /api/checkout/summary, which takes the attempt's snapshot of prices and its key.</summary>
    public async Task<Storefront.Web.Api.CartView> OpenCheckoutAsync()
    {
        using var response = await Http.GetAsync("/api/checkout/summary");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<Storefront.Web.Api.CartView>(response.Content))!;
    }

    /// <summary>A JSON call to the BFF, with the antiforgery header unless told otherwise.</summary>
    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body = null, bool withCsrf = true)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = System.Net.Http.Json.JsonContent.Create(body);
        }

        if (withCsrf)
        {
            request.Headers.Add("X-CSRF-TOKEN", await CsrfTokenAsync());
        }

        return await Http.SendAsync(request);
    }

    public void Dispose() => Http.Dispose();

    [GeneratedRegex("""<meta name="csrf-token" content="([^"]+)" />""")]
    private static partial Regex MetaToken();

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex FormToken();
}
