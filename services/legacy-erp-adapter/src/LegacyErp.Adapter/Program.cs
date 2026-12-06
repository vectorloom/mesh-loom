using BuildingBlocks.Observability;
using BuildingBlocks.ServiceAuth;
using FluentValidation;
using LegacyErp.Adapter;
using LegacyErp.Contracts;

var builder = WebApplication.CreateBuilder(args);

// Logs (Serilog to console and Seq), traces and metrics (OpenTelemetry), health telemetry:
// the shared setup every host uses (BuildingBlocks.Observability, docs/architecture.md section 16).
builder.AddObservability("LegacyErp.Adapter");

builder.Services.AddProblemDetails();
builder.Services.AddSingleton<OrderRecordStore>();
builder.Services.AddValidatorsFromAssemblyContaining<SubmitOrderRecordRequestValidator>();

// Milestone 7b: the ERP endpoints are called only by Workers.Erp (and the E2E checks), so both
// require the InternalService policy (X-Internal-Api-Key), like every other Enterprise Systems
// write endpoint. Health checks stay open.
builder.Services.AddInternalServiceAuth();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo { Title = "LegacyErp.Adapter", Version = "v1" });
    // X-Internal-Api-Key, advertised on the InternalService endpoints.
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
app.UseSwaggerUI(options => options.SwaggerEndpoint("/swagger/v1/swagger.json", "LegacyErp.Adapter v1"));

app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();

app.MapHealthChecks("/health", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = _ => true });

// Deliberately NOT under /v1 — these endpoints model a legacy ERP's own wire format and
// routing conventions, not ours (see docs/coding-standards.md's versioning rule, which this
// service intentionally departs from for realism).
app.MapPost("/erp/SubmitOrderRecord", async (
    SubmitOrderRecordRequest request,
    IValidator<SubmitOrderRecordRequest> validator,
    OrderRecordStore store,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    // The ERP's key is our OrderId (Workers.Erp sends it as ORDR_ID), so its lines can be found
    // in Seq by OrderId, like FakeShippingCarrier's OrderReference. Anything else opens no scope.
    using var orderScope = Guid.TryParse(request.ORDR_ID, out var orderId) ? logger.BeginOrderScope(orderId) : null;

    var validation = await validator.ValidateAsync(request, cancellationToken);
    if (!validation.IsValid)
    {
        return Results.ValidationProblem(validation.ToDictionary());
    }

    var result = await store.SubmitAsync(request, cancellationToken);
    switch (result.Outcome)
    {
        case SubmitOutcome.Conflict:
            // An ERP doesn't silently overwrite a record: a different one under the same key means
            // the caller's mapping or data changed, and a person has to look.
            logger.LogWarning(
                "Refused order record {OrderRecordId}: a different record is already stored under it.",
                request.ORDR_ID);
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "A different order record already exists for this ORDR_ID.",
                detail: $"ORDR_ID {request.ORDR_ID} is already recorded with different values; the ERP does not overwrite records.");

        case SubmitOutcome.Replayed:
            logger.LogInformation("Order record {OrderRecordId} was already stored; replayed it.", request.ORDR_ID);
            return Results.Ok(new SubmitOrderRecordResponse(result.Stored.ORDR_ID, OrderRecordFormat.ReceiptDuplicate, result.Stored));

        default:
            // No customer name in the log line: personal data the ERP needs, but Seq doesn't.
            logger.LogInformation(
                "Stored order record {OrderRecordId}: total {TotalAmount}, date {OrderDate}, status {StatusCode}.",
                request.ORDR_ID,
                request.TOT_AMT,
                request.ORDR_DT,
                request.STAT_CD);
            return Results.Ok(new SubmitOrderRecordResponse(result.Stored.ORDR_ID, OrderRecordFormat.ReceiptAccepted, result.Stored));
    }
})
.RequireAuthorization(InternalServiceAuthDefaults.PolicyName)
.WithName("SubmitOrderRecord")
.WithSummary("Legacy-style endpoint accepting a flat order record. Idempotent by ORDR_ID.")
.Produces<SubmitOrderRecordResponse>()
.ProducesValidationProblem()
.ProducesProblem(StatusCodes.Status401Unauthorized)
.ProducesProblem(StatusCodes.Status409Conflict);

// Milestone 7b: read one record back, for the E2E tests and manual checks.
app.MapGet("/erp/OrderRecords/{ordrId}", (string ordrId, OrderRecordStore store) =>
    store.Find(ordrId) is { } record
        ? Results.Ok(record)
        : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No order record with this ORDR_ID."))
.RequireAuthorization(InternalServiceAuthDefaults.PolicyName)
.WithName("GetOrderRecord")
.WithSummary("The order record stored under an ORDR_ID.")
.Produces<SubmitOrderRecordRequest>()
.ProducesProblem(StatusCodes.Status401Unauthorized)
.ProducesProblem(StatusCodes.Status404NotFound);

app.Run();

public partial class Program;
