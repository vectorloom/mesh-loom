using System.Text;
using Asp.Versioning;
using Azure;
using Azure.Messaging.EventGrid;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using FluentValidation;
using Integration.EventBus;
using Integration.EventBus.EventGrid;
using MassTransit;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Orders.Api.Auth;
using Orders.Api.Orders;
using Orders.Api.ServiceBus;
using Orders.Api.Validation;
using Orders.Infrastructure;
using Orders.Infrastructure.Outbox;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, services, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .ReadFrom.Services(services)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Service", "Orders.Api")
    .WriteTo.Console()
    .WriteTo.Seq(context.Configuration["Seq:ServerUrl"] ?? "http://localhost:5341"));

builder.Services.AddProblemDetails();

builder.Services.AddDbContext<OrdersDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("OrdersDb")));

builder.Services.AddMediatR(cfg => cfg.RegisterServicesFromAssemblyContaining<Program>());
builder.Services.AddTransient(typeof(MediatR.IPipelineBehavior<,>), typeof(ValidationBehavior<,>));
builder.Services.AddValidatorsFromAssemblyContaining<CreateOrderCommandValidator>();

builder.Services.AddIntegrationEventBus();
builder.Services.AddScoped<IEventGridOutboxWriter, EventGridOutboxDbWriter>();

var serviceBusConnectionString = builder.Configuration["ServiceBus:ConnectionString"]
    ?? throw new InvalidOperationException("ServiceBus:ConnectionString is not configured.");
var serviceBusAdminConnectionString = builder.Configuration["ServiceBus:AdminConnectionString"]
    ?? throw new InvalidOperationException("ServiceBus:AdminConnectionString is not configured.");

// Shared with the MassTransit bus configuration below and with ServiceBusHealthCheck (readiness
// actually checks Service Bus connectivity, not just that the process is up -- see
// docs/coding-standards.md).
builder.Services.AddSingleton(new ServiceBusClient(serviceBusConnectionString));
builder.Services.AddSingleton(new ServiceBusAdministrationClient(serviceBusAdminConnectionString));

builder.Services.AddMassTransit(x =>
{
    x.AddEntityFrameworkOutbox<OrdersDbContext>(o =>
    {
        o.UseSqlServer();
        o.UseBusOutbox();
    });

    x.UsingAzureServiceBus((context, cfg) =>
    {
        ServiceBusEmulatorSupport.LowerEntityDefaultsForEmulator();

        var serviceBusClient = context.GetRequiredService<ServiceBusClient>();
        var adminClient = context.GetRequiredService<ServiceBusAdministrationClient>();

        // hostAddress is just MassTransit's logical namespace identifier here, not a network
        // target -- both clients above already carry the real connection details.
        cfg.Host(new Uri("sb://servicebus-emulator"), serviceBusClient, adminClient);
    });
});

builder.Services.AddSingleton(new EventGridPublisherClient(
    new Uri(builder.Configuration["EventGrid:Endpoint"] ?? throw new InvalidOperationException("EventGrid:Endpoint is not configured.")),
    new AzureKeyCredential(builder.Configuration["EventGrid:AccessKey"] ?? "local-dev-key")));
builder.Services.AddHostedService<EventGridOutboxDispatcher>();

builder.Services.Configure<PartnerAuthOptions>(builder.Configuration.GetSection(PartnerAuthOptions.SectionName));
builder.Services.AddSingleton<PartnerTokenService>();

var partnerAuthOptions = builder.Configuration.GetSection(PartnerAuthOptions.SectionName).Get<PartnerAuthOptions>()
    ?? throw new InvalidOperationException("PartnerAuth configuration section is missing.");

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = partnerAuthOptions.Issuer,
            ValidAudience = partnerAuthOptions.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(partnerAuthOptions.SigningKey)),
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
        };
    });

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("PartnerApi", policy => policy.RequireClaim("scope", "partner.orders"));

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
    .AddCheck<ServiceBusHealthCheck>("service-bus", tags: ["ready"]);

var app = builder.Build();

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
v1.MapOrderEndpoints().RequireAuthorization("PartnerApi");

if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
    await db.Database.MigrateAsync();
}

app.Run();

public partial class Program;
