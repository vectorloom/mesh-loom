using Inventory.Contracts;
using Inventory.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Inventory.Api.Products;

public static class ProductEndpoints
{
    public static RouteGroupBuilder MapProductEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/products", async (InventoryDbContext db, int skip = 0, int take = 20, CancellationToken cancellationToken = default) =>
        {
            skip = Math.Max(skip, 0);
            take = Math.Clamp(take, 1, 100);

            var query = db.Products.OrderBy(p => p.Name);
            var totalCount = await query.CountAsync(cancellationToken);
            var items = await query.Skip(skip).Take(take).ToListAsync(cancellationToken);

            var response = new PagedResponse<ProductResponse>(
                items.Select(p => p.ToResponse()).ToList(),
                skip,
                take,
                totalCount);

            return Results.Ok(response);
        })
        .WithName("GetProducts")
        .WithSummary("List products (paged).")
        .Produces<PagedResponse<ProductResponse>>();

        group.MapGet("/products/{id:guid}", async (Guid id, InventoryDbContext db, CancellationToken cancellationToken) =>
        {
            var product = await db.Products.FindAsync([id], cancellationToken);
            return product is null
                ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Product not found.")
                : Results.Ok(product.ToResponse());
        })
        .WithName("GetProductById")
        .WithSummary("Get a single product by id.")
        .Produces<ProductResponse>()
        .ProducesProblem(StatusCodes.Status404NotFound);

        return group;
    }
}
