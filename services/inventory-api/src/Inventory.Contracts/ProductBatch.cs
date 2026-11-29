namespace Inventory.Contracts;

/// <summary>
/// GET /v1/products/batch?ids=a,b,c (Milestone 6b): several products in one read, for Orders.Api
/// to price an order. The response is a plain list of <see cref="ProductResponse"/>; an unknown id
/// is left out, not an error.
/// </summary>
public static class ProductBatch
{
    public const string Route = "v1/products/batch";

    /// <summary>The most ids one call may ask for (after removing duplicates). It is at least
    /// Orders.Api's most lines per order, so one call always prices a whole order.</summary>
    public const int MaxIds = 50;

    /// <summary>The relative URL for <paramref name="ids"/>, comma-separated.</summary>
    public static string For(IEnumerable<Guid> ids) => $"{Route}?ids={string.Join(',', ids)}";
}
