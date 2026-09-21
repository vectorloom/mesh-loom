using MediatR;
using Microsoft.EntityFrameworkCore;
using Orders.Contracts;
using Orders.Infrastructure;

namespace Orders.Api.Orders;

public record GetOrderQuery(Guid OrderId) : IRequest<OrderResponse?>;

public class GetOrderQueryHandler(OrdersDbContext db) : IRequestHandler<GetOrderQuery, OrderResponse?>
{
    public async Task<OrderResponse?> Handle(GetOrderQuery query, CancellationToken cancellationToken)
    {
        var order = await db.Orders
            .Include(o => o.Lines)
            .AsNoTracking()
            .SingleOrDefaultAsync(o => o.Id == query.OrderId, cancellationToken);

        return order is null ? null : OrderMapping.ToResponse(order);
    }
}
