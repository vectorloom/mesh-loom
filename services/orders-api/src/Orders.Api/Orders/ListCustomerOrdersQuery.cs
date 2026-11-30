using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Orders.Contracts;
using Orders.Infrastructure;

namespace Orders.Api.Orders;

/// <summary>Milestone 5: one customer's orders, newest first, for the Storefront's "my orders"
/// page (GET /v1/orders?customerId=). Since Milestone 6b, only the orders <paramref name="ClientId"/>
/// created (none for a null client).</summary>
public record ListCustomerOrdersQuery(string CustomerId, int Skip, int Take, string? ClientId) : IRequest<OrderListResponse>;

public class ListCustomerOrdersQueryValidator : AbstractValidator<ListCustomerOrdersQuery>
{
    public const int MaxTake = 50;

    public ListCustomerOrdersQueryValidator()
    {
        RuleFor(q => q.CustomerId).NotEmpty().MaximumLength(200);
        RuleFor(q => q.Skip).GreaterThanOrEqualTo(0);
        RuleFor(q => q.Take).InclusiveBetween(1, MaxTake);
    }
}

public class ListCustomerOrdersQueryHandler(OrdersDbContext db) : IRequestHandler<ListCustomerOrdersQuery, OrderListResponse>
{
    public async Task<OrderListResponse> Handle(ListCustomerOrdersQuery query, CancellationToken cancellationToken)
    {
        if (query.ClientId is null)
        {
            // As in GetOrderQueryHandler: "== null" would match every order placed before 6b.
            return new OrderListResponse([], query.Skip, query.Take, 0);
        }

        var orders = db.Orders.AsNoTracking().Where(o => o.CustomerId == query.CustomerId && o.CreatedByClientId == query.ClientId);
        var totalCount = await orders.CountAsync(cancellationToken);
        var page = await orders
            .OrderByDescending(o => o.CreatedAt)
            .Skip(query.Skip)
            .Take(query.Take)
            .Include(o => o.Lines)
            .ToListAsync(cancellationToken);

        return new OrderListResponse(page.Select(OrderMapping.ToResponse).ToList(), query.Skip, query.Take, totalCount);
    }
}
