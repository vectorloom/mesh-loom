using MediatR;
using Orders.Contracts;

namespace Orders.Api.Orders;

public static class OrderEndpoints
{
    public static RouteGroupBuilder MapOrderEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/orders", async (
            CreateOrderRequest request,
            ISender mediator,
            CancellationToken cancellationToken) =>
        {
            var response = await mediator.Send(new CreateOrderCommand(request), cancellationToken);
            return Results.Created($"/v1/orders/{response.OrderId}", response);
        })
        .WithName("CreateOrder")
        .WithSummary("Places an order. Persists it as Pending and enqueues both integration-event outboxes in the same transaction.")
        .Produces<OrderResponse>(StatusCodes.Status201Created)
        .ProducesValidationProblem();

        group.MapGet("/orders/{id:guid}", async (
            Guid id,
            ISender mediator,
            CancellationToken cancellationToken) =>
        {
            var response = await mediator.Send(new GetOrderQuery(id), cancellationToken);
            return response is null
                ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Order not found.")
                : Results.Ok(response);
        })
        .WithName("GetOrder")
        .Produces<OrderResponse>()
        .ProducesProblem(StatusCodes.Status404NotFound);

        return group;
    }

    /// <summary>
    /// Endpoints for the Processing-layer workers, not partners. Program.cs maps these into a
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

        return group;
    }
}
