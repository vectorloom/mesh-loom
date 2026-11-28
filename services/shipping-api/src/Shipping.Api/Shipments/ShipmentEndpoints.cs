using BuildingBlocks.Observability;
using BuildingBlocks.ServiceAuth;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Shipping.Contracts;
using Shipping.Infrastructure;

namespace Shipping.Api.Shipments;

public static class ShipmentEndpoints
{
    public static RouteGroupBuilder MapShipmentEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/shipments", async (
            CreateShipmentRequest request,
            IValidator<CreateShipmentRequest> validator,
            ShipmentService shipments,
            ILogger<ShipmentService> logger,
            CancellationToken cancellationToken) =>
        {
            using var orderScope = logger.BeginOrderScope(request.OrderId);
            var validation = await validator.ValidateAsync(request, cancellationToken);
            if (!validation.IsValid)
            {
                return Results.ValidationProblem(validation.ToDictionary());
            }

            var response = await shipments.CreateAsync(request, cancellationToken);
            logger.LogInformation("Shipment {ShipmentId} for order {OrderId}: {ShipmentStatus}.", response.Id, request.OrderId, response.Status);
            return Results.Ok(response);
        })
        .RequireAuthorization(InternalServiceAuthDefaults.PolicyName)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .WithName("CreateShipment")
        .WithSummary("Create a shipment for an order. Idempotent, keyed by OrderId.")
        .Produces<ShipmentResponse>();

        group.MapPost("/shipments/by-order/{orderId:guid}/cancel", async (
            Guid orderId,
            ShipmentService shipments,
            ILogger<ShipmentService> logger,
            CancellationToken cancellationToken) =>
        {
            using var orderScope = logger.BeginOrderScope(orderId);
            var response = await shipments.CancelByOrderAsync(orderId, cancellationToken);
            logger.LogInformation("Cancellation for order {OrderId}: {Cancelled}.", orderId, response is null ? "conflict" : "done");
            return response is null
                ? Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Shipment conflict.",
                    detail: "The shipment changed concurrently. Retry the request.")
                : Results.Ok(response);
        })
        .RequireAuthorization(InternalServiceAuthDefaults.PolicyName)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .WithName("CancelShipmentByOrder")
        .WithSummary("Compensation keyed by OrderId: cancels the order's shipment, or records a Cancelled tombstone if it has none, so a later create for the order returns the tombstone. Idempotent.")
        .Produces<CancelShipmentResponse>()
        .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/shipments/{id:guid}/carrier-details", async (
            Guid id,
            RecordCarrierDetailsRequest request,
            IValidator<RecordCarrierDetailsRequest> validator,
            ShipmentService shipments,
            CancellationToken cancellationToken) =>
        {
            var validation = await validator.ValidateAsync(request, cancellationToken);
            if (!validation.IsValid)
            {
                return Results.ValidationProblem(validation.ToDictionary());
            }

            var response = await shipments.RecordCarrierDetailsAsync(id, request, cancellationToken);
            return response is null
                ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Shipment not found.")
                : Results.Ok(response);
        })
        .RequireAuthorization(InternalServiceAuthDefaults.PolicyName)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .WithName("RecordCarrierDetails")
        .WithSummary("Record the carrier's tracking number and estimated delivery date. Idempotent: the same details again change nothing.")
        .Produces<ShipmentResponse>()
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/shipments/{orderId:guid}", async (Guid orderId, ShippingDbContext db, CancellationToken cancellationToken) =>
        {
            var shipment = await db.Shipments.SingleOrDefaultAsync(s => s.OrderId == orderId, cancellationToken);
            return shipment is null
                ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Shipment not found.")
                : Results.Ok(shipment.ToResponse());
        })
        .WithName("GetShipmentByOrderId")
        .WithSummary("Get the shipment for an order.")
        .Produces<ShipmentResponse>()
        .ProducesProblem(StatusCodes.Status404NotFound);

        return group;
    }
}
