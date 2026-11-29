using System.Text.Json;
using Storefront.Web.Cart;

namespace Storefront.Web.Checkout;

/// <summary>One line of a checkout snapshot: what the checkout page showed for it.</summary>
public sealed record SnapshotLine(Guid ProductId, string Name, int Quantity, decimal UnitPrice);

/// <summary>
/// What the checkout page showed the customer (Milestone 6b part 5): the cart's lines and the unit
/// price displayed for each, read from Inventory.Api when the page loaded, and the attempt's
/// Idempotency-Key. Placing the order sends exactly these prices and this key; nothing is
/// re-priced at submit, and no price ever comes from the browser.
/// </summary>
public sealed record CheckoutSnapshot(string IdempotencyKey, IReadOnlyList<SnapshotLine> Lines)
{
    /// <summary>True while the cart still holds exactly these products and quantities.</summary>
    public bool Matches(IReadOnlyList<CartLine> cart) =>
        cart.Count == Lines.Count
        && cart.OrderBy(l => l.ProductId).Select(l => (l.ProductId, l.Quantity))
            .SequenceEqual(Lines.OrderBy(l => l.ProductId).Select(l => (l.ProductId, l.Quantity)));
}

/// <summary>
/// The customer's current checkout attempt, kept in the session (Milestone 6b): a
/// <see cref="CheckoutSnapshot"/> of what the checkout page showed, and the Idempotency-Key every
/// POST /v1/orders of the attempt sends. A double click, a retry by the HTTP pipeline after a
/// timeout or a 5xx, and a reload of the page with the cart unchanged all reuse it, so they place
/// one order. It ends when the order is placed, when Orders.Api refuses it (prices changed, or the
/// key was already used for a different order), or when the cart no longer matches it; the next
/// checkout page load then prices the cart afresh, with a new key. Dropping a refused attempt's
/// key is safe: Orders.Api stores no refusal under a key.
/// </summary>
public sealed class CheckoutAttempt(IHttpContextAccessor accessor)
{
    private const string SessionKey = "checkout.attempt.v2";

    private ISession Session => accessor.HttpContext?.Session
        ?? throw new InvalidOperationException("The checkout attempt needs an HTTP request with a session.");

    public async Task<CheckoutSnapshot?> CurrentAsync(CancellationToken cancellationToken)
    {
        await Session.LoadAsync(cancellationToken);
        var json = Session.GetString(SessionKey);
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<CheckoutSnapshot>(json);
        }
        catch (JsonException)
        {
            Session.Remove(SessionKey);
            return null;
        }
    }

    public async Task SaveAsync(CheckoutSnapshot snapshot, CancellationToken cancellationToken)
    {
        await Session.LoadAsync(cancellationToken);
        Session.SetString(SessionKey, JsonSerializer.Serialize(snapshot));
        await Session.CommitAsync(cancellationToken);
    }

    /// <summary>Ends the attempt: the next checkout page load takes a new snapshot and key.</summary>
    public async Task EndAsync(CancellationToken cancellationToken)
    {
        await Session.LoadAsync(cancellationToken);
        Session.Remove(SessionKey);
        await Session.CommitAsync(cancellationToken);
    }
}
