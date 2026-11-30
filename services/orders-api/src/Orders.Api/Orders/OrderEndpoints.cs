using System.Security.Claims;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Orders.Api.Auth;
using Orders.Api.Idempotency;
using Orders.Contracts;

namespace Orders.Api.Orders;

public static class OrderEndpoints
{
    public static RouteGroupBuilder MapOrderEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/orders", async (
            CreateOrderRequest request,
            [FromHeader(Name = IdempotencyOptions.HeaderName)] string? idempotencyKey,
            ClaimsPrincipal user,
            HttpContext httpContext,
            ISender mediator,
            CancellationToken cancellationToken) =>
        {
            var result = await mediator.Send(new CreateOrderCommand(request, user.PartnerClientId(), idempotencyKey), cancellationToken);
            if (result.Body is null)
            {
                return Results.Created(result.Location, result.Order);
            }

            // With a key, the first response and every replay are the same stored bytes.
            httpContext.Response.Headers.Location = result.Location;
            if (result.Replayed)
            {
                httpContext.Response.Headers[IdempotencyOptions.ReplayedHeaderName] = "true";
            }

            return Results.Content(result.Body, "application/json; charset=utf-8", System.Text.Encoding.UTF8, result.StatusCode);
        })
        .WithName("CreateOrder")
        .WithSummary("Places an order, priced from Inventory.Api (a price that isn't the current one is a 409, an unknown product a 422). Persists it as Pending and enqueues both integration-event outboxes in the same transaction.")
        .Produces<OrderResponse>(StatusCodes.Status201Created)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        // Milestone 6b: a partner client reads only the orders it created. Any other order, including
        // one placed before 6b (no client recorded), is the same 404 as a missing one: a 403 would
        // confirm the order exists (docs/architecture.md section 18).
        group.MapGet("/orders/{id:guid}", async (
            Guid id,
            ClaimsPrincipal user,
            ISender mediator,
            CancellationToken cancellationToken) =>
        {
            var response = await mediator.Send(new GetOrderQuery(id, user.PartnerClientId()), cancellationToken);
            return response is null
                ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Order not found.")
                : Results.Ok(response);
        })
        .WithName("GetOrder")
        .WithSummary("One order, if the calling client placed it; any other order is 404.")
        .Produces<OrderResponse>()
        .ProducesProblem(StatusCodes.Status404NotFound);

        // Milestone 5, for the Storefront's "my orders" page. Since Milestone 6b only the calling
        // client's orders for that customer are listed, as for GET /v1/orders/{id}.
        group.MapGet("/orders", async (
            string? customerId,
            ClaimsPrincipal user,
            ISender mediator,
            CancellationToken cancellationToken,
            int skip = 0,
            int take = 20) =>
            Results.Ok(await mediator.Send(new ListCustomerOrdersQuery(customerId ?? string.Empty, skip, take, user.PartnerClientId()), cancellationToken)))
        .WithName("ListCustomerOrders")
        .WithSummary("One customer's orders placed by the calling client, newest first (paged; customerId required, take 1-50).")
        .Produces<OrderListResponse>()
        .ProducesValidationProblem();

        return group;
    }

    /// <summary>
    /// Endpoints for the Processing-layer workers, the fulfillment saga and back-office review,
    /// not partners. Program.cs maps these into a
    /// route group requiring the "InternalService" policy (X-Internal-Api-Key), separate from the
    /// partner-facing /v1/orders group's JwtBearer "PartnerApi" policy.
    /// </summary>
    public static RouteGroupBuilder MapInternalOrderEndpoints(this RouteGroupBuilder group)
    {
        group.MapPut("/orders/{id:guid}/status", async (
            Guid id,
            UpdateOrderStatusRequest request,
            ISender mediator,
            CancellationToken cancellationToken) =>
        {
            var response = await mediator.Send(new UpdateOrderStatusCommand(id, request), cancellationToken);
            return response is null
                ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Order not found.")
                : Results.Ok(response);
        })
        .WithName("UpdateOrderStatus")
        .WithSummary("Moves an order to a new status per the domain's transition table. Repeating the current status is a no-op.")
        .Produces<OrderResponse>()
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        group.MapGet("/orders/{id:guid}/payment-method", async (Guid id, ISender mediator, CancellationToken cancellationToken) =>
        {
            var response = await mediator.Send(new GetPaymentMethodQuery(id), cancellationToken);
            return response is null
                ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No payment method for this order.")
                : Results.Ok(response);
        })
        .WithName("GetPaymentMethod")
        .WithSummary("The order's payment-method token, for the payment worker to fetch just before charging (Milestone 4b). Internal key only; the token is never logged unmasked.")
        .Produces<PaymentMethodResponse>()
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/orders/{id:guid}/approve", (Guid id, ReviewDecisionRequest? request, ISender mediator, CancellationToken cancellationToken) =>
            ReviewAsync(new ReviewOrderCommand(id, ReviewDecision.Approve, request?.Reason), mediator, cancellationToken))
        .WithName("ApproveOrder")
        .WithSummary("Releases an order held for review: PendingReview -> Pending, then OrderPlaced (RequiresReview = false) through the outbox, which starts the fulfillment saga. Approving an already approved (Pending) order is a no-op.")
        .Produces<OrderResponse>()
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        group.MapPost("/orders/{id:guid}/reject", (Guid id, ReviewDecisionRequest? request, ISender mediator, CancellationToken cancellationToken) =>
            ReviewAsync(new ReviewOrderCommand(id, ReviewDecision.Reject, request?.Reason), mediator, cancellationToken))
        .WithName("RejectOrder")
        .WithSummary("Rejects an order held for review: PendingReview -> Failed. Rejecting an already Failed order is a no-op.")
        .Produces<OrderResponse>()
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        return group;
    }

    private static async Task<IResult> ReviewAsync(ReviewOrderCommand command, ISender mediator, CancellationToken cancellationToken)
    {
        var response = await mediator.Send(command, cancellationToken);
        return response is null
            ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Order not found.")
            : Results.Ok(response);
    }
}
