using FluentValidation;
using LegacyErp.Adapter;
using LegacyErp.Contracts;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, services, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .ReadFrom.Services(services)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Service", "LegacyErp.Adapter")
    .WriteTo.Console()
    .WriteTo.Seq(context.Configuration["Seq:ServerUrl"] ?? "http://localhost:5341"));

builder.Services.AddProblemDetails();
builder.Services.AddSingleton<OrderRecordStore>();
builder.Services.AddValidatorsFromAssemblyContaining<SubmitOrderRecordRequestValidator>();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo { Title = "LegacyErp.Adapter", Version = "v1" });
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
app.UseSwaggerUI(options => options.SwaggerEndpoint("/swagger/v1/swagger.json", "LegacyErp.Adapter v1"));

app.UseHttpsRedirection();

app.MapHealthChecks("/health", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = _ => true });

// Deliberately NOT under /v1 — this endpoint models a legacy ERP's own wire format and
// routing conventions, not ours (see docs/coding-standards.md's versioning rule, which this
// one endpoint intentionally departs from for realism).
app.MapPost("/erp/SubmitOrderRecord", async (
    SubmitOrderRecordRequest request,
    IValidator<SubmitOrderRecordRequest> validator,
    OrderRecordStore store,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    var validation = await validator.ValidateAsync(request, cancellationToken);
    if (!validation.IsValid)
    {
        return Results.ValidationProblem(validation.ToDictionary());
    }

    logger.LogInformation(
        "Received legacy order record {OrderId} for {CustomerName}, total {TotalAmount}.",
        request.ORDR_ID,
        request.CUST_NM,
        request.TOT_AMT);

    await store.AppendAsync(request, cancellationToken);

    return Results.Ok(new { received = true, request.ORDR_ID });
})
.WithName("SubmitOrderRecord")
.WithSummary("Legacy-style endpoint accepting a flat order record.")
.Produces(StatusCodes.Status200OK);

app.Run();

public partial class Program;
