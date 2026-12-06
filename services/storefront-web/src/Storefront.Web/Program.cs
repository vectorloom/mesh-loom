using BuildingBlocks.Data;
using BuildingBlocks.Messaging.Workers;
using BuildingBlocks.Observability;
using FluentValidation;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Storefront.Web.Cart;
using Storefront.Web.Checkout;
using Storefront.Web.Downstream;
using Storefront.Web.Errors;
using Storefront.Web.Identity;

var builder = WebApplication.CreateBuilder(args);

// Logs (Serilog to console and Seq), traces and metrics (OpenTelemetry), health telemetry:
// the shared setup every host uses (BuildingBlocks.Observability, docs/architecture.md section 16).
builder.AddObservability("Storefront.Web");

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<BffExceptionHandler>();

// --- Customers: ASP.NET Core Identity (cookie auth) in the StorefrontIdentity database ---
// Milestone 7c (ADR 0031): a deadlock victim (SQL Server 1205) is retried, nothing else; a
// connection error or timeout leaves a write's outcome unknown, so it surfaces instead.
builder.Services.AddDbContext<StorefrontIdentityDbContext>(options =>
    options.UseSqlServer(
        builder.Configuration.GetConnectionString("StorefrontIdentity"),
        sql => sql.RetryDeadlocks(builder.Configuration)));
builder.Services
    .AddIdentity<IdentityUser, IdentityRole>(options =>
    {
        options.User.RequireUniqueEmail = true;
        options.Password.RequiredLength = 8;
        options.Password.RequireNonAlphanumeric = false;
        options.Password.RequireUppercase = false;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.SignIn.RequireConfirmedAccount = false; // no mail provider in this sample
    })
    .AddEntityFrameworkStores<StorefrontIdentityDbContext>()
    .AddDefaultTokenProviders();
builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.Name = ".MeshLoom.Storefront";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.LoginPath = "/Account/Login";
    options.SlidingExpiration = true;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);

    // The JSON endpoints answer 401/403; only pages redirect to the login form.
    options.Events.OnRedirectToLogin = context => ApiAware(context, StatusCodes.Status401Unauthorized);
    options.Events.OnRedirectToAccessDenied = context => ApiAware(context, StatusCodes.Status403Forbidden);

    static Task ApiAware(Microsoft.AspNetCore.Authentication.RedirectContext<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions> context, int status)
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.StatusCode = status;
            return Task.CompletedTask;
        }

        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    }
});

// --- The cart: the session, on the distributed memory cache (no cart database) ---
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession(options =>
{
    options.Cookie.Name = ".MeshLoom.Cart";
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.IdleTimeout = TimeSpan.FromHours(2);
});
builder.Services.AddHttpContextAccessor();
builder.Services.Configure<CartOptions>(builder.Configuration.GetSection(CartOptions.SectionName));
builder.Services.AddScoped<SessionCart>();
builder.Services.AddScoped<CartService>();
builder.Services.AddScoped<CheckoutService>();
builder.Services.AddValidatorsFromAssemblyContaining<CheckoutRequestValidator>();

// --- Downstream APIs: typed clients on the shared resilient pipeline (explicit timeouts, retries,
// circuit breaker, 2 s connect timeout), never with the internal API key ---
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.Configure<OrdersApiAuthOptions>(builder.Configuration.GetSection(OrdersApiAuthOptions.SectionName));
builder.Services.AddSingleton<PartnerTokenProvider>();
builder.Services.AddTransient<PartnerTokenHandler>();
builder.Services.AddDownstreamApiClient<InventoryApiClient>("InventoryApi:BaseUrl", builder.Configuration, o => o.SendInternalApiKey = false);
// Milestone 7: OrdersApi:BaseUrl is the gateway (services/api-gateway), not Orders.Api itself. The two
// Orders clients get longer timeouts than the shared ones (OrdersApi:Resilience over
// DownstreamHttp:Resilience): an attempt (25 s) outlasts the gateway's own timeout to Orders.Api
// (20 s), which outlasts Orders.Api's pricing call (15 s), so the innermost timeout fires first and
// a gateway 504 comes back as an answer. A 429 from the gateway is retried only when its Retry-After
// is at most OrdersApi:MaxRetryAfter; a longer one is the "we're busy" ProblemDetails right away.
var ordersMaxRetryAfter = builder.Configuration.GetValue("OrdersApi:MaxRetryAfter", TimeSpan.FromSeconds(5));
builder.Services.AddDownstreamApiClient<PartnerTokenClient>("OrdersApi:BaseUrl", builder.Configuration, o =>
{
    o.SendInternalApiKey = false;
    o.ResilienceOverridesKey = "OrdersApi:Resilience";
    o.MaxRetryAfter = ordersMaxRetryAfter;
});
// Milestone 6b: POST /v1/orders is retried like any other call now (RetryUnsafeMethods left at its
// default, true): it always carries the checkout attempt's Idempotency-Key (CheckoutAttempt), so a
// retry after a lost response, a gateway 504 or a 429 replays the order instead of placing a second.
builder.Services.AddDownstreamApiClient<OrdersApiClient>("OrdersApi:BaseUrl", builder.Configuration, o =>
    {
        o.SendInternalApiKey = false;
        o.ResilienceOverridesKey = "OrdersApi:Resilience";
        o.MaxRetryAfter = ordersMaxRetryAfter;
    })
    .AddHttpMessageHandler<PartnerTokenHandler>();
builder.Services.AddScoped<CheckoutAttempt>();

// --- MVC pages and the /api controllers; every unsafe request needs an antiforgery token ---
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-TOKEN";
    options.Cookie.Name = ".MeshLoom.Antiforgery";
    options.Cookie.SameSite = SameSiteMode.Strict;
});
builder.Services.AddControllersWithViews(options => options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()))
    // Controllers come from this assembly only. MVC would otherwise scan every referenced ASP.NET
    // Core assembly, including BuildingBlocks.ServiceAuth, whose optional Swagger helper is
    // compiled against Swashbuckle, which the Storefront doesn't ship.
    .ConfigureApplicationPartManager(parts =>
    {
        foreach (var part in parts.ApplicationParts.Where(p => p.Name != typeof(Program).Assembly.GetName().Name).ToList())
        {
            parts.ApplicationParts.Remove(part);
        }
    });

builder.Services.AddHealthChecks()
    .AddDbContextCheck<StorefrontIdentityDbContext>(name: "identity-db", tags: ["ready"])
    .AddDownstreamApiCheck("inventory-api", "InventoryApi:BaseUrl", tags: ["ready"])
    // OrdersApi:BaseUrl is the gateway (Milestone 7), so this asks for the gateway's /health/ready,
    // which checks Orders.Api. Its /health (liveness) would report ready while Orders.Api is down.
    .AddDownstreamApiCheck("orders-api", "OrdersApi:BaseUrl", tags: ["ready"], healthPath: "health/ready");

var app = builder.Build();

// Fail fast on missing secrets (after Build(), so test overrides are visible). Nothing is
// committed: compose builds these from infra/.env, a local run takes them from user-secrets.
if (string.IsNullOrWhiteSpace(app.Configuration.GetConnectionString("StorefrontIdentity")))
{
    throw new InvalidOperationException(
        "ConnectionStrings:StorefrontIdentity is not configured. For a local run: dotnet user-secrets set \"ConnectionStrings:StorefrontIdentity\" \"<connection string>\" --project services/storefront-web/src/Storefront.Web. " +
        "In docker-compose it comes from infra/.env (STOREFRONT_SVC_PASSWORD; see infra/.env.example).");
}

OrdersApiAuthOptions.ThrowIfNotConfigured(app.Services.GetRequiredService<IOptions<OrdersApiAuthOptions>>().Value);

app.UseExceptionHandler("/Home/Error");

// An empty error response becomes ProblemDetails on /api (e.g. the 401 for a signed-out checkout)
// and the friendly error page everywhere else.
app.UseWhen(context => context.Request.Path.StartsWithSegments("/api"), api => api.UseStatusCodePages());
app.UseWhen(context => !context.Request.Path.StartsWithSegments("/api"), pages => pages.UseStatusCodePagesWithReExecute("/Home/Status/{0}"));
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseSession();
app.UseAuthentication();
app.UseAuthorization();

app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });

app.MapControllerRoute(name: "default", pattern: "{controller=Home}/{action=Index}/{id?}");

// Development (compose included) applies pending migrations at startup, like every service; a real
// deployment would run them as a separate step (docs/architecture.md section 5).
if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<StorefrontIdentityDbContext>();
    if (db.Database.IsRelational())
    {
        await db.Database.MigrateAsync();
    }
}

app.Run();

public partial class Program;
