using MediatR;
using Microsoft.EntityFrameworkCore;
using Orders.Contracts;
using Orders.Infrastructure;

namespace Orders.Api.Orders;

/// <param name="ClientId">Milestone 6b: the calling partner client. Only an order it created is
/// found; null finds nothing.</param>
public record GetOrderQuery(Guid OrderId, string? ClientId) : IRequest<OrderResponse?>;

public class GetOrderQueryHandler(OrdersDbContext db) : IRequestHandler<GetOrderQuery, OrderResponse?>
{
    public async Task<OrderResponse?> Handle(GetOrderQuery query, CancellationToken cancellationToken)
    {
        // A null client matches nothing. Checked here, because EF Core would turn "== null" into
        // IS NULL and match every order placed before Milestone 6b.
        if (query.ClientId is null)
        {
            return null;
        }

        var order = await db.Orders
            .Include(o => o.Lines)
            .AsNoTracking()
            .SingleOrDefaultAsync(o => o.Id == query.OrderId && o.CreatedByClientId == query.ClientId, cancellationToken);

        return order is null ? null : OrderMapping.ToResponse(order);
    }
}
