using BuildingBlocks.ServiceAuth;
using FakeShippingCarrier.Contracts;
using FluentValidation;

namespace FakeShippingCarrier;

public static class CarrierShipmentEndpoints
{
    private const string IdempotencyKeyHeader = "Idempotency-Key";

    public static RouteGroupBuilder MapCarrierShipmentEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/carrier/shipments", async (
            CreateCarrierShipmentRequest request,
            HttpRequest httpRequest,
            IValidator<CreateCarrierShipmentRequest> validator,
            CarrierShipmentService carrier,
            CancellationToken cancellationToken) =>
        {
            if (!httpRequest.Headers.TryGetValue(IdempotencyKeyHeader, out var values) || string.IsNullOrWhiteSpace(values.FirstOrDefault()))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Missing Idempotency-Key header.",
                    detail: $"The '{IdempotencyKeyHeader}' header is required so retried requests are handled idempotently.");
            }

            var validation = await validator.ValidateAsync(request, cancellationToken);
            if (!validation.IsValid)
            {
                return Results.ValidationProblem(validation.ToDictionary());
            }

            var result = carrier.Create(values.First()!, request);
            return Results.Ok(result);
        })
        .RequireAuthorization(InternalServiceAuthDefaults.PolicyName)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .WithName("CreateCarrierShipment")
        .WithSummary("Book a carrier shipment. Idempotent via the Idempotency-Key header.")
        .Produces<CarrierShipmentResult>();

        return group;
    }
}
