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
            CancellationToken cancellationToken) =>
        {
            var validation = await validator.ValidateAsync(request, cancellationToken);
            if (!validation.IsValid)
            {
                return Results.ValidationProblem(validation.ToDictionary());
            }

            var response = await shipments.CreateAsync(request, cancellationToken);
            return Results.Ok(response);
        })
        .RequireAuthorization(InternalServiceAuthDefaults.PolicyName)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .WithName("CreateShipment")
        .WithSummary("Create a shipment for an order. Idempotent, keyed by OrderId.")
        .Produces<ShipmentResponse>();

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
