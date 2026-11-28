using BuildingBlocks.Observability;
using BuildingBlocks.ServiceAuth;
using FluentValidation;
using Inventory.Contracts;

namespace Inventory.Api.Reservations;

public static class ReservationEndpoints
{
    public static RouteGroupBuilder MapReservationEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/reservations", async (
            ReserveStockRequest request,
            IValidator<ReserveStockRequest> validator,
            ReservationService reservations,
            ILogger<ReservationService> logger,
            CancellationToken cancellationToken) =>
        {
            using var orderScope = logger.BeginOrderScope(request.OrderId);
            var validation = await validator.ValidateAsync(request, cancellationToken);
            if (!validation.IsValid)
            {
                return Results.ValidationProblem(validation.ToDictionary());
            }

            var outcome = await reservations.ReserveAsync(request, cancellationToken);
            logger.LogInformation("Reservation for order {OrderId}: {ReservationOutcome}.", request.OrderId, outcome.GetType().Name);
            return outcome switch
            {
                ReserveOutcome.Success success => Results.Ok(success.Result),
                ReserveOutcome.InsufficientStock insufficient => Results.UnprocessableEntity(insufficient.Result),
                ReserveOutcome.AlreadyCancelled cancelled => Results.UnprocessableEntity(cancelled.Result),
                ReserveOutcome.Conflict => Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Reservation conflict.",
                    detail: "The requested stock changed concurrently. Retry the request."),
                _ => Results.Problem(statusCode: StatusCodes.Status500InternalServerError),
            };
        })
        .RequireAuthorization(InternalServiceAuthDefaults.PolicyName)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .WithName("ReserveStock")
        .WithSummary("Reserve stock for an order. Idempotent, keyed by OrderId.")
        .Produces<ReservationResult>()
        .Produces<ReservationResult>(StatusCodes.Status422UnprocessableEntity)
        .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/reservations/by-order/{orderId:guid}/release", async (
            Guid orderId,
            ReservationService reservations,
            ILogger<ReservationService> logger,
            CancellationToken cancellationToken) =>
        {
            using var orderScope = logger.BeginOrderScope(orderId);
            var outcome = await reservations.ReleaseByOrderAsync(orderId, cancellationToken);
            logger.LogInformation("Release for order {OrderId}: {ReleaseOutcome}.", orderId, outcome.GetType().Name);
            return outcome switch
            {
                ReleaseOutcome.Success success => Results.Ok(success.Result),
                _ => Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Reservation conflict.",
                    detail: "The reservation changed concurrently. Retry the request."),
            };
        })
        .RequireAuthorization(InternalServiceAuthDefaults.PolicyName)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .WithName("ReleaseReservationByOrder")
        .WithSummary("Compensation keyed by OrderId: releases the order's reservation, or records a Cancelled tombstone if it has none, so a later reservation request for the order is refused. Idempotent.")
        .Produces<ReservationResult>()
        .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/reservations", async (
            Guid? orderId,
            ReservationService reservations,
            CancellationToken cancellationToken) =>
        {
            if (orderId is null || orderId == Guid.Empty)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["orderId"] = ["The orderId query parameter is required."],
                });
            }

            var reservation = await reservations.FindByOrderAsync(orderId.Value, cancellationToken);
            return reservation is null
                ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No reservation for this order.")
                : Results.Ok(reservation);
        })
        .RequireAuthorization(InternalServiceAuthDefaults.PolicyName)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .WithName("FindReservationByOrder")
        .WithSummary("The reservation recorded for an order (GET /v1/reservations?orderId=...), so compensation can release by OrderId without creating one.")
        .Produces<ReservationResult>()
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/reservations/{id:guid}/release", async (
            Guid id,
            ReservationService reservations,
            CancellationToken cancellationToken) =>
        {
            var outcome = await reservations.ReleaseAsync(id, cancellationToken);
            return outcome switch
            {
                ReleaseOutcome.Success success => Results.Ok(success.Result),
                ReleaseOutcome.NotFound => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Reservation not found."),
                ReleaseOutcome.Conflict => Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Reservation conflict.",
                    detail: "The reservation changed concurrently. Retry the request."),
                _ => Results.Problem(statusCode: StatusCodes.Status500InternalServerError),
            };
        })
        .RequireAuthorization(InternalServiceAuthDefaults.PolicyName)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .WithName("ReleaseReservation")
        .WithSummary("Release a reservation, restoring its stock. Idempotent — releasing an already-released reservation is a no-op.")
        .Produces<ReservationResult>()
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict);

        return group;
    }
}
