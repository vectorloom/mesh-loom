using Inventory.Contracts;
using Inventory.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Inventory.Api.Products;

public static class ProductEndpoints
{
    private const string CaseInsensitiveCollation = "SQL_Latin1_General_CP1_CI_AS";

    public static RouteGroupBuilder MapProductEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/products", async (InventoryDbContext db, string? category = null, int skip = 0, int take = 20, CancellationToken cancellationToken = default) =>
        {
            skip = Math.Max(skip, 0);
            take = Math.Clamp(take, 1, 100);

            IQueryable<Inventory.Domain.Product> products = db.Products;
            if (!string.IsNullOrWhiteSpace(category))
            {
                // Exact match, case-insensitive whatever the database's default collation is.
                var wanted = category.Trim();
                products = products.Where(p => EF.Functions.Collate(p.Category, CaseInsensitiveCollation) == wanted);
            }

            var query = products.OrderBy(p => p.Name);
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
        .WithSummary("List products (paged), optionally only one category (exact match, case-insensitive).")
        .Produces<PagedResponse<ProductResponse>>();

        group.MapGet("/products/categories", async (InventoryDbContext db, CancellationToken cancellationToken) =>
        {
            IReadOnlyList<string> categories = await db.Products
                .Select(p => p.Category)
                .Distinct()
                .OrderBy(c => c)
                .ToListAsync(cancellationToken);
            return Results.Ok(categories);
        })
        .WithName("GetProductCategories")
        .WithSummary("The distinct product categories, sorted.")
        .Produces<IReadOnlyList<string>>();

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
