using MediatR;
using Orders.Contracts;

namespace Orders.Api.Orders;

/// <param name="CreatedByClientId">Milestone 6b: the calling partner client (its token's client_id),
/// recorded on the order so only that client can read it back. Null only where no partner is
/// involved (tests that send the command directly).</param>
public record CreateOrderCommand(CreateOrderRequest Request, string? CreatedByClientId = null) : IRequest<OrderResponse>;
