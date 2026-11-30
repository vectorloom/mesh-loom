using MediatR;
using Orders.Contracts;

namespace Orders.Api.Orders;

/// <param name="CreatedByClientId">Milestone 6b: the calling partner client (its token's client_id),
/// recorded on the order so only that client can read it back. Null only where no partner is
/// involved (tests that send the command directly).</param>
/// <param name="IdempotencyKey">Milestone 6b: the optional Idempotency-Key header. With one, the
/// same client sending the same key and body again gets the first response replayed instead of a
/// second order. Needs <paramref name="CreatedByClientId"/>: keys are per client.</param>
public record CreateOrderCommand(CreateOrderRequest Request, string? CreatedByClientId = null, string? IdempotencyKey = null)
    : IRequest<CreateOrderResult>;

/// <summary>What POST /v1/orders answers.</summary>
/// <param name="Order">The order as first placed (for a replay, as stored with the key).</param>
/// <param name="StatusCode">201.</param>
/// <param name="Body">The response body as first sent, when a key was used (so a replay is
/// byte-for-byte the original); null without a key.</param>
/// <param name="Replayed">True when this answers a repeated key instead of placing an order.</param>
public record CreateOrderResult(OrderResponse Order, int StatusCode, string? Body, bool Replayed)
{
    public string Location => $"/v1/orders/{Order.OrderId}";
}
