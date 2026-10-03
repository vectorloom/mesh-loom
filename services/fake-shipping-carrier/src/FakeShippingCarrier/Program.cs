using Asp.Versioning;
using BuildingBlocks.ServiceAuth;
using FakeShippingCarrier;
using FluentValidation;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, services, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .ReadFrom.Services(services)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Service", "FakeShippingCarrier")
    .WriteTo.Console()
    .WriteTo.Seq(context.Configuration["Seq:ServerUrl"] ?? "http://localhost:5341"));

builder.Services.AddProblemDetails();
builder.Services.AddSingleton<CarrierShipmentService>();
builder.Services.Configure<ShippingCarrierOptions>(builder.Configuration.GetSection(ShippingCarrierOptions.SectionName));
builder.Services.AddValidatorsFromAssemblyContaining<CreateCarrierShipmentRequestValidator>();

// Single hand-registered "v1" Swagger doc below -- no per-version auto-discovery
// needed, so the ApiExplorer integration package is skipped (AV0021).
builder.Services.AddApiVersioning(options =>
{
    options.DefaultApiVersion = new ApiVersion(1, 0);
    options.AssumeDefaultVersionWhenUnspecified = true;
    options.ReportApiVersions = true;
});

// Every endpoint here is called only by the Processing-layer workers, so all require the
// InternalService policy (X-Internal-Api-Key). Health checks stay open.
builder.Services.AddInternalServiceAuth();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo { Title = "FakeShippingCarrier", Version = "v1" });
    // X-Internal-Api-Key, advertised only on the InternalService endpoints.
    options.AddInternalApiKeySecurity();
});

builder.Services.AddHealthChecks();

var app = builder.Build();

app.UseExceptionHandler(exceptionHandlerApp =>
{
    exceptionHandlerApp.Run(async httpContext =>
    {
        await Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: "An unexpected error occurred.")
            .ExecuteAsync(httpContext);
    });
});

app.UseSwagger();
app.UseSwaggerUI(options => options.SwaggerEndpoint("/swagger/v1/swagger.json", "FakeShippingCarrier v1"));

app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();

app.MapHealthChecks("/health", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = _ => true });

var apiVersionSet = app.NewApiVersionSet()
    .HasApiVersion(new ApiVersion(1, 0))
    .ReportApiVersions()
    .Build();

var v1 = app.MapGroup("/v1").WithApiVersionSet(apiVersionSet);
v1.MapCarrierShipmentEndpoints();

app.Run();

public partial class Program;
