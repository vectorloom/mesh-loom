using System.Text.Json;

namespace Storefront.Web.Cart;

/// <summary>One cart line as the session stores it: what and how many, never a price or name.
/// Prices are always re-read from Inventory.Api.</summary>
public sealed record CartLine(Guid ProductId, int Quantity);

public sealed class CartOptions
{
    public const string SectionName = "Cart";

    /// <summary>The most of one product a cart line may hold.</summary>
    public int MaxQuantityPerLine { get; set; } = 10;

    /// <summary>The most distinct products a cart may hold.</summary>
    public int MaxLines { get; set; } = 20;
}

/// <summary>
/// The cart, kept in the ASP.NET Core session (backed by the distributed memory cache; no cart
/// database). It stores only ProductId and Quantity per line. Anonymous visitors have one too:
/// browsing and the cart need no login, only checkout does.
/// </summary>
public sealed class SessionCart(IHttpContextAccessor accessor)
{
    private const string Key = "cart.v1";

    private ISession Session => accessor.HttpContext?.Session
        ?? throw new InvalidOperationException("The cart needs an HTTP request with a session.");

    public async Task<IReadOnlyList<CartLine>> GetAsync(CancellationToken cancellationToken)
    {
        await Session.LoadAsync(cancellationToken);
        var json = Session.GetString(Key);
        if (json is null)
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<CartLine>>(json) ?? [];
        }
        catch (JsonException)
        {
            // A session written by an incompatible version: start over rather than fail.
            Session.Remove(Key);
            return [];
        }
    }

    public Task SaveAsync(IReadOnlyList<CartLine> lines, CancellationToken cancellationToken)
    {
        if (lines.Count == 0)
        {
            Session.Remove(Key);
        }
        else
        {
            Session.SetString(Key, JsonSerializer.Serialize(lines));
        }

        return Session.CommitAsync(cancellationToken);
    }

    public Task ClearAsync(CancellationToken cancellationToken) => SaveAsync([], cancellationToken);
}
