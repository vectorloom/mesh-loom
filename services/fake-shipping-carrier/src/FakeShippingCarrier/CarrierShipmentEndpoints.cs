using BuildingBlocks.Observability;
using BuildingBlocks.ServiceAuth;
using FakeShippingCarrier.Contracts;
using FluentValidation;
using Microsoft.Extensions.Options;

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
            IOptionsMonitor<ShippingCarrierOptions> options,
            ILogger<CarrierShipmentService> logger,
            CancellationToken cancellationToken) =>
        {
            using var orderScope = Guid.TryParse(request.OrderReference, out var orderId) ? logger.BeginOrderScope(orderId) : null;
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

            if (options.CurrentValue.RejectAllShipments)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status422UnprocessableEntity,
                    title: "Shipment rejected by the carrier.",
                    detail: "The carrier cannot deliver to this address (ShippingCarrier:RejectAllShipments is on).");
            }

            var result = carrier.Create(values.First()!, request);
            return Results.Ok(result);
        })
        .RequireAuthorization(InternalServiceAuthDefaults.PolicyName)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .WithName("CreateCarrierShipment")
        .WithSummary("Book a carrier shipment. Idempotent via the Idempotency-Key header.")
        .Produces<CarrierShipmentResult>()
        .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        group.MapPost("/carrier/shipments/{shipmentId:guid}/cancel", (Guid shipmentId, CarrierShipmentService carrier) =>
            Results.Ok(carrier.Cancel(shipmentId)))
        .RequireAuthorization(InternalServiceAuthDefaults.PolicyName)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .WithName("CancelCarrierShipment")
        .WithSummary("Cancels the booking for a shipment (by ShipmentId). Idempotent; a shipment never booked gets a cancellation tombstone, and a later booking for it returns the tombstone.")
        .Produces<CarrierShipmentResult>();

        return group;
    }
}
