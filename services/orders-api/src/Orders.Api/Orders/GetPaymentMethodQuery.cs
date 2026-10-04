using MediatR;
using Microsoft.EntityFrameworkCore;
using Orders.Contracts;
using Orders.Infrastructure;

namespace Orders.Api.Orders;

/// <summary>Null when the order doesn't exist or has no payment method (an order placed before
/// Milestone 3a); the endpoint maps both to 404.</summary>
public record GetPaymentMethodQuery(Guid OrderId) : IRequest<PaymentMethodResponse?>;

/// <summary>
/// Milestone 4b: the payment token lives only in OrdersDb (and the gateway), not in OrderPlaced or
/// the saga's history, so Workers.Payment reads it here just in time. Logs nothing about the token.
/// </summary>
public class GetPaymentMethodQueryHandler(OrdersDbContext db) : IRequestHandler<GetPaymentMethodQuery, PaymentMethodResponse?>
{
    public async Task<PaymentMethodResponse?> Handle(GetPaymentMethodQuery query, CancellationToken cancellationToken)
    {
        var token = await db.Orders
            .AsNoTracking()
            .Where(o => o.Id == query.OrderId)
            .Select(o => o.PaymentMethodToken)
            .SingleOrDefaultAsync(cancellationToken);

        return string.IsNullOrEmpty(token) ? null : new PaymentMethodResponse(query.OrderId, token);
    }
}
