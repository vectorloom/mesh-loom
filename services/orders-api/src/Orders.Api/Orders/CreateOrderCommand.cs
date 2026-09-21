using MediatR;
using Orders.Contracts;

namespace Orders.Api.Orders;

public record CreateOrderCommand(CreateOrderRequest Request) : IRequest<OrderResponse>;
