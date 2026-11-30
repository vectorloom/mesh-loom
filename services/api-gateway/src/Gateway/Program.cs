using BuildingBlocks.Observability;
using Gateway;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// Logs (Serilog to console and Seq), traces and metrics (OpenTelemetry), health telemetry: the shared
// setup every host uses (BuildingBlocks.Observability, docs/architecture.md section 16). The gateway
// is a public edge, so Observability:AcceptIncomingTraceContext applies as for the Storefront: on
// locally (the E2E tests send a traceparent), off for an internet-facing deployment.
builder.AddObservability("Gateway");

builder.Services.AddProblemDetails();

// JWT validation (the same rules and key as Orders.Api) and the per-client and per-IP limits.
builder.Services.AddEdgeAuthentication(builder.Configuration);
builder.Services.AddEdgeRateLimiting(builder.Configuration);

// Routes and the Orders.Api destination come from ReverseProxy in configuration (appsettings.json;
// compose overrides the address). No URL is written in code.
builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddEdgeTransforms();

builder.Services.AddHttpClient(OrdersApiReadinessCheck.HttpClientName, http => http.Timeout = TimeSpan.FromSeconds(5));
builder.Services.AddHealthChecks()
    .AddCheck<OrdersApiReadinessCheck>("orders-api", tags: ["ready"]);

var app = builder.Build();

// Fail fast without Orders.Api's signing key (infra/.env or user-secrets), naming the fix.
PartnerTokenValidationOptions.ThrowIfNotConfigured(app.Services.GetRequiredService<IOptions<PartnerTokenValidationOptions>>().Value);

app.UseExceptionHandler();

// Every error without a body becomes ProblemDetails: an unknown path's 404, and YARP's 502 (Orders.Api
// unreachable) and 504 (Orders.Api slower than the cluster's ActivityTimeout). Orders.Api's own
// ProblemDetails pass through untouched.
app.UseStatusCodePages();

// First, before routing and authentication: /v1/internal/** is a 404 whatever the request carries.
app.UseInternalRoutesDenied();

app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

// After authorization, so the per-client partition is the token's validated client_id.
app.UseRateLimiter();

app.MapHealthChecks("/health", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });

app.MapReverseProxy();

// Anything no route matches: a ProblemDetails 404, never forwarded.
app.MapFallback(context => GatewayProblems.WriteAsync(context, StatusCodes.Status404NotFound, "Not found."));

app.Run();

public partial class Program;
