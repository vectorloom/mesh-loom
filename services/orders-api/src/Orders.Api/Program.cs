using BuildingBlocks.Data;
using System.Text;
using Asp.Versioning;
using Azure;
using Azure.Messaging.EventGrid.Namespaces;
using BuildingBlocks.Messaging;
using BuildingBlocks.Messaging.Workers;
using BuildingBlocks.Observability;
using BuildingBlocks.ServiceAuth;
using FluentValidation;
using Integration.EventBus;
using Integration.EventBus.EventGrid;
using MassTransit;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Orders.Api.Auth;
using Orders.Api.FeatureFlags;
using Orders.Api.Idempotency;
using Orders.Api.Orders;
using Orders.Api.Pricing;
using Orders.Api.Validation;
using Orders.Contracts;
using Orders.Domain;
using Orders.Infrastructure;
using Orders.Infrastructure.Outbox;
using Microsoft.FeatureManagement;
using Processing.Rules;

var builder = WebApplication.CreateBuilder(args);

// Logs (Serilog to console and Seq), traces and metrics (OpenTelemetry), health telemetry:
// the shared setup every host uses (BuildingBlocks.Observability, docs/architecture.md section 16).
builder.AddObservability("Orders.Api");

builder.Services.AddProblemDetails();

// Milestone 7c (ADR 0031): a deadlock victim (SQL Server 1205) is retried, nothing else; a
// connection error or timeout leaves a write's outcome unknown, so it surfaces instead.
builder.Services.AddDbContext<OrdersDbContext>(options =>
    options.UseSqlServer(
        builder.Configuration.GetConnectionString("OrdersDb"),
        sql => sql.RetryDeadlocks(builder.Configuration)));

builder.Services.AddMediatR(cfg => cfg.RegisterServicesFromAssemblyContaining<Program>());
builder.Services.AddTransient(typeof(MediatR.IPipelineBehavior<,>), typeof(ValidationBehavior<,>));
builder.Services.AddValidatorsFromAssemblyContaining<CreateOrderCommandValidator>();

// First-order high-value review rule (FraudCheck:HighValueThreshold), applied when an order is
// placed -- see CreateOrderCommandHandler.
builder.Services.AddFraudChecks(builder.Configuration);

// Milestone 7: the rule above sits behind the FraudCheck feature flag (FeatureManagement:FraudCheck in
// appsettings.json; FeatureManagement__FraudCheck in compose; Azure App Configuration in Azure),
// evaluated on every order and failing closed: a missing flag runs the rule (FraudCheckToggle,
// docs/architecture.md section 19).
builder.Services.AddFeatureManagement();
builder.Services.AddSingleton<FraudCheckToggle>();
builder.Services.AddSingleton<IFraudCheckToggle>(sp => sp.GetRequiredService<FraudCheckToggle>());

// Milestone 6b: current prices for CreateOrderCommandHandler, from Inventory.Api's open product
// reads (GET /v1/products/batch). The shared downstream pipeline (timeouts, retries, breaker from
// DownstreamHttp:Resilience, 2 s connect timeout); no internal key, as the reads are public. It
// sends only GETs, so the default retry of every method is safe.
builder.Services.AddDownstreamApiClient<InventoryApiClient>(
    InventoryApiClient.BaseUrlKey,
    builder.Configuration,
    o => o.SendInternalApiKey = false);

// Milestone 6b: Idempotency-Key on POST /v1/orders. Keys live Idempotency:KeyLifetime (24 h);
// an hourly sweep deletes expired ones.
builder.Services.Configure<IdempotencyOptions>(builder.Configuration.GetSection(IdempotencyOptions.SectionName));
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddHostedService<IdempotencyKeyCleanupService>();

builder.Services.AddIntegrationEventBus();
builder.Services.AddScoped<IEventGridOutboxWriter, EventGridOutboxDbWriter>();

// Shared with the MassTransit bus configuration below and with the Service Bus readiness check
// (readiness actually checks Service Bus connectivity, not just that the process is up -- see
// docs/coding-standards.md).
builder.Services.AddServiceBusClients();

builder.Services.AddMassTransit(x =>
{
    x.AddEntityFrameworkOutbox<OrdersDbContext>(o =>
    {
        o.UseSqlServer();
        o.UseBusOutbox();
    });

    x.UsingAzureServiceBus((context, cfg) => cfg.UseServiceBusEmulatorHost(context));
});

// The Event Grid leg publishes to a namespace topic (pull delivery exists only there -- see
// docs/architecture.md section 2): EventGrid:Endpoint is the namespace endpoint, EventGrid:TopicName
// the topic. Resolved lazily from the container's IConfiguration (not builder.Configuration) so
// WebApplicationFactory's config overrides reach it -- see AddServiceBusClients' remarks. Retries
// and the network timeout are explicit; the outbox dispatcher retries any row that still fails on
// its next poll.
builder.Services.AddSingleton(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var options = new EventGridSenderClientOptions();
    options.Retry.MaxRetries = 2;
    options.Retry.Mode = Azure.Core.RetryMode.Exponential;
    options.Retry.NetworkTimeout = TimeSpan.FromSeconds(10);
    return new EventGridSenderClient(
        new Uri(configuration["EventGrid:Endpoint"] ?? throw new InvalidOperationException("EventGrid:Endpoint is not configured.")),
        configuration["EventGrid:TopicName"] ?? throw new InvalidOperationException("EventGrid:TopicName is not configured."),
        new AzureKeyCredential(configuration["EventGrid:AccessKey"] ?? "local-dev-key"),
        options);
});
builder.Services.AddHostedService<EventGridOutboxDispatcher>();

builder.Services.Configure<PartnerAuthOptions>(builder.Configuration.GetSection(PartnerAuthOptions.SectionName));
builder.Services.AddSingleton<PartnerTokenService>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();

// Configured from the built container's PartnerAuthOptions rather than builder.Configuration, so
// WebApplicationFactory's test overrides (which apply only at Build()) reach it: since Milestone 5
// the signing key and client secrets come only from user-secrets or infra/.env, and the tests
// supply their own.
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<Microsoft.Extensions.Options.IOptions<PartnerAuthOptions>>((options, partnerAuth) =>
    {
        var partner = partnerAuth.Value;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = partner.Issuer,
            ValidAudience = partner.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(partner.SigningKey ?? string.Empty)),
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
        };
    });

builder.Services.AddAuthorizationBuilder()
    // Milestone 6b: the partner order endpoints are scoped to the calling client, so a token must
    // say which client it is (every token PartnerTokenService issues does).
    .AddPolicy("PartnerApi", policy => policy
        .RequireClaim(PartnerClaims.Scope, PartnerClaims.OrdersScope)
        .RequireClaim(PartnerClaims.ClientId));

// Worker-facing endpoints (/v1/internal/...): adds the InternalApiKey scheme and InternalService
// policy alongside partner JwtBearer, which stays the default scheme.
builder.Services.AddInternalServiceAuth();

// Single hand-registered "v1" Swagger doc below -- no per-version auto-discovery
// needed, so the ApiExplorer integration package is skipped (matches Inventory.Api).
builder.Services.AddApiVersioning(options =>
{
    options.DefaultApiVersion = new ApiVersion(1, 0);
    options.AssumeDefaultVersionWhenUnspecified = true;
    options.ReportApiVersions = true;
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo { Title = "Orders.Api", Version = "v1" });
    // X-Internal-Api-Key, advertised only on the InternalService endpoints.
    options.AddInternalApiKeySecurity();
    // Milestone 6b: describes the Idempotency-Key header on POST /v1/orders.
    options.OperationFilter<IdempotencyKeyOperationFilter>();
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        Description = "Obtain a token from POST /connect/token (client_credentials grant) and paste it here.",
    });
    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" },
            },
            []
        },
    });
});

builder.Services.AddHealthChecks()
    .AddDbContextCheck<OrdersDbContext>(name: "sql-server", tags: ["ready"])
    .AddServiceBusQueueCheck("order-placed-trigger", tags: ["ready"]);

var app = builder.Build();

// Fail fast on a missing connection string rather than at the first query. Checked on
// app.Configuration after Build() so WebApplicationFactory's test overrides are visible. No
// credentials are committed: docker-compose builds this from infra/.env, and a local run takes
// it from user-secrets (see README, "Required secrets").
if (string.IsNullOrWhiteSpace(app.Configuration.GetConnectionString("OrdersDb")))
{
    throw new InvalidOperationException(
        "ConnectionStrings:OrdersDb is not configured. For a local run: dotnet user-secrets set \"ConnectionStrings:OrdersDb\" \"<connection string>\" --project services/orders-api/src/Orders.Api. " +
        "In docker-compose it comes from infra/.env (see infra/.env.example).");
}

// Milestone 5: the partner token signing key and every client secret are secrets too, so nothing
// is committed and there are no defaults (README, "Required secrets").
PartnerAuthOptions.ThrowIfNotConfigured(app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<PartnerAuthOptions>>().Value);

// Milestone 7: the FraudCheck flag's state, once (a missing flag also logs FraudCheckFlagMissing).
// Only a record of the start: every order reads the flag again.
await app.Services.GetRequiredService<FraudCheckToggle>().LogStartupStateAsync();

app.UseExceptionHandler(exceptionHandlerApp =>
{
    exceptionHandlerApp.Run(async httpContext =>
    {
        var exception = httpContext.Features.Get<IExceptionHandlerFeature>()?.Error;

        switch (exception)
        {
            case ValidationException validationException:
                httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
                var errors = validationException.Errors
                    .GroupBy(e => e.PropertyName)
                    .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray());
                await Results.ValidationProblem(errors).ExecuteAsync(httpContext);
                break;
            case InvalidOrderStatusTransitionException transitionException:
                await Results.Problem(
                    statusCode: StatusCodes.Status422UnprocessableEntity,
                    title: "Illegal order status transition.",
                    detail: transitionException.Message).ExecuteAsync(httpContext);
                break;
            // Milestone 6b: an order that can't be priced from Inventory.Api. Nothing was written.
            case UnknownProductsException unknown:
                await Results.Problem(
                    statusCode: StatusCodes.Status422UnprocessableEntity,
                    type: OrderProblemTypes.UnknownProduct,
                    title: "Unknown product.",
                    detail: string.Join(" ", unknown.Lines.Select(l => $"Line {l.Line} names product {l.ProductId}, which doesn't exist.")),
                    extensions: new Dictionary<string, object?> { [OrderProblemExtensions.UnknownLines] = unknown.Lines }).ExecuteAsync(httpContext);
                break;
            case PriceChangedException changed:
                await Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    type: OrderProblemTypes.PriceChanged,
                    title: "Prices changed.",
                    detail: "One or more lines don't have the current price. Nothing was placed: review the prices and send the order again.",
                    extensions: new Dictionary<string, object?> { [OrderProblemExtensions.PriceChanges] = changed.Changes }).ExecuteAsync(httpContext);
                break;
            case IdempotencyKeyReusedException:
                await Results.Problem(
                    statusCode: StatusCodes.Status422UnprocessableEntity,
                    type: OrderProblemTypes.IdempotencyKeyReused,
                    title: "Idempotency-Key reused.",
                    detail: "This client already used this Idempotency-Key for a different request. Nothing was placed: use a new key for a new order.").ExecuteAsync(httpContext);
                break;
            case PricingUnavailableException:
                httpContext.Response.Headers.RetryAfter = "5";
                await Results.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    type: OrderProblemTypes.PricingUnavailable,
                    title: "Prices can't be checked right now.",
                    detail: "Nothing was placed. Try again shortly.").ExecuteAsync(httpContext);
                break;
            case DbUpdateConcurrencyException:
                await Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Order conflict.",
                    detail: "The order changed concurrently. Retry the request.").ExecuteAsync(httpContext);
                break;
            default:
                await Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: "An unexpected error occurred.").ExecuteAsync(httpContext);
                break;
        }
    });
});

app.UseSwagger();
app.UseSwaggerUI(options => options.SwaggerEndpoint("/swagger/v1/swagger.json", "Orders.Api v1"));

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

app.MapTokenEndpoint();

var apiVersionSet = app.NewApiVersionSet()
    .HasApiVersion(new ApiVersion(1, 0))
    .ReportApiVersions()
    .Build();

var v1 = app.MapGroup("/v1").WithApiVersionSet(apiVersionSet);
v1.MapOrderEndpoints().RequireAuthorization("PartnerApi").WithOrderTelemetryFromRoute();

// Mapped off app, not nested under v1: MapOrderEndpoints returns the v1 group itself, so the
// "PartnerApi" requirement above applies to everything under v1 -- workers have no partner token.
app.MapGroup("/v1/internal")
    .WithApiVersionSet(apiVersionSet)
    .MapInternalOrderEndpoints()
    .RequireAuthorization(InternalServiceAuthDefaults.PolicyName)
    .WithOrderTelemetryFromRoute();

if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
    await db.Database.MigrateAsync();
}

app.Run();

public partial class Program;
