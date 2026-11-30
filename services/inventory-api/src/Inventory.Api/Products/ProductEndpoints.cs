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

        // Milestone 6b: several products by id in one read, so Orders.Api can price an order
        // with one call. Open like the other product reads. Duplicates count once; unknown ids are
        // left out of the list rather than failing the call (the caller decides what a missing
        // product means); more than ProductBatch.MaxIds distinct ids, none, or one that isn't a
        // Guid is a 400.
        group.MapGet("/products/batch", async (InventoryDbContext db, string? ids, CancellationToken cancellationToken) =>
        {
            var parts = (ids ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var wanted = new HashSet<Guid>();
            foreach (var part in parts)
            {
                if (!Guid.TryParse(part, out var id))
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["ids"] = [$"'{Truncate(part)}' is not a product id."] });
                }

                wanted.Add(id);
            }

            if (wanted.Count == 0)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["ids"] = ["Give at least one product id."] });
            }

            if (wanted.Count > ProductBatch.MaxIds)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["ids"] = [$"Give at most {ProductBatch.MaxIds} product ids."] });
            }

            IReadOnlyList<ProductResponse> found = (await db.Products
                    .AsNoTracking()
                    .Where(p => wanted.Contains(p.Id))
                    .ToListAsync(cancellationToken))
                .Select(p => p.ToResponse())
                .ToList();
            return Results.Ok(found);
        })
        .WithName("GetProductsByIds")
        .WithSummary($"Several products by id (ids=a,b,c; at most {ProductBatch.MaxIds} distinct). Unknown ids are left out.")
        .Produces<IReadOnlyList<ProductResponse>>()
        .ProducesValidationProblem();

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

    private static string Truncate(string value) => value.Length <= 40 ? value : value[..40] + "...";
}
