using Asp.Versioning;
using BuildingBlocks.Data;
using BuildingBlocks.Observability;
using BuildingBlocks.ServiceAuth;
using FluentValidation;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Shipping.Api.Shipments;
using Shipping.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

// Logs (Serilog to console and Seq), traces and metrics (OpenTelemetry), health telemetry:
// the shared setup every host uses (BuildingBlocks.Observability, docs/architecture.md section 16).
builder.AddObservability("Shipping.Api");

builder.Services.AddProblemDetails();

// Milestone 7c (ADR 0031): a deadlock victim (SQL Server 1205) is retried, nothing else; a
// connection error or timeout leaves a write's outcome unknown, so it surfaces instead.
builder.Services.AddDbContext<ShippingDbContext>(options =>
    options.UseSqlServer(
        builder.Configuration.GetConnectionString("ShippingDb"),
        sql => sql.RetryDeadlocks(builder.Configuration)));

builder.Services.AddScoped<ShipmentService>();
builder.Services.AddValidatorsFromAssemblyContaining<CreateShipmentRequestValidator>();

// Single hand-registered "v1" Swagger doc below -- no per-version auto-discovery
// needed, so the ApiExplorer integration package is skipped (AV0021).
builder.Services.AddApiVersioning(options =>
{
    options.DefaultApiVersion = new ApiVersion(1, 0);
    options.AssumeDefaultVersionWhenUnspecified = true;
    options.ReportApiVersions = true;
});

// State-changing endpoints the Processing-layer workers call require the InternalService policy
// (X-Internal-Api-Key); read endpoints stay open for the Storefront.
builder.Services.AddInternalServiceAuth();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo { Title = "Shipping.Api", Version = "v1" });
    // X-Internal-Api-Key, advertised only on the InternalService endpoints.
    options.AddInternalApiKeySecurity();
});

builder.Services.AddHealthChecks()
    .AddDbContextCheck<ShippingDbContext>(name: "sql-server", tags: ["ready"]);

var app = builder.Build();

// Fail fast on a missing connection string rather than at the first query. Checked on
// app.Configuration after Build() so WebApplicationFactory's test overrides are visible. No
// credentials are committed: docker-compose builds this from infra/.env, and a local run takes
// it from user-secrets (see README, "Required secrets").
if (string.IsNullOrWhiteSpace(app.Configuration.GetConnectionString("ShippingDb")))
{
    throw new InvalidOperationException(
        "ConnectionStrings:ShippingDb is not configured. For a local run: dotnet user-secrets set \"ConnectionStrings:ShippingDb\" \"<connection string>\" --project services/shipping-api/src/Shipping.Api. " +
        "In docker-compose it comes from infra/.env (see infra/.env.example).");
}

app.UseExceptionHandler(exceptionHandlerApp =>
{
    exceptionHandlerApp.Run(async httpContext =>
    {
        // A conflicting concurrent update to a Shipment (RowVersion) is a 409 the caller can
        // retry, never a bare 500 (docs/coding-standards.md, "Optimistic concurrency").
        var result = httpContext.Features.Get<IExceptionHandlerFeature>()?.Error is DbUpdateConcurrencyException
            ? Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Shipment conflict.",
                detail: "The shipment changed concurrently. Retry the request.")
            : Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: "An unexpected error occurred.");
        await result.ExecuteAsync(httpContext);
    });
});

app.UseSwagger();
app.UseSwaggerUI(options => options.SwaggerEndpoint("/swagger/v1/swagger.json", "Shipping.Api v1"));

app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();

app.MapHealthChecks("/health", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = _ => false,
});
app.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
});

var apiVersionSet = app.NewApiVersionSet()
    .HasApiVersion(new ApiVersion(1, 0))
    .ReportApiVersions()
    .Build();

var v1 = app.MapGroup("/v1").WithApiVersionSet(apiVersionSet);
v1.MapShipmentEndpoints();

if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<ShippingDbContext>();
    await db.Database.MigrateAsync();
}

app.Run();

public partial class Program;
