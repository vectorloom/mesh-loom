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
}
