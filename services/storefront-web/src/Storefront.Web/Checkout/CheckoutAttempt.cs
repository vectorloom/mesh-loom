namespace Storefront.Web.Checkout;

/// <summary>
/// Milestone 6b: the Idempotency-Key of the customer's current checkout attempt, kept in the
/// session from the moment the checkout page is shown until Orders.Api has confirmed the order.
/// Every POST /v1/orders of the attempt sends it: a double-clicked "Place order", a retry by the
/// HTTP pipeline after a timeout or a 5xx, or the customer trying again after an error all reach
/// Orders.Api with the same key, so they place one order and the repeats get it replayed.
/// <para>
/// It is created when the checkout page renders (not at the POST), so two concurrent POSTs from a
/// double click both read the same key from the session. A refusal (prices changed, an unknown
/// product, a validation error) keeps it: Orders.Api doesn't store refusals, so the fixed cart can
/// go with the same key. It is replaced only after a placed order, or when Orders.Api says the key
/// was already used for a different request.
/// </para>
/// </summary>
public sealed class CheckoutAttempt(IHttpContextAccessor accessor)
{
    private const string SessionKey = "checkout.idempotencyKey.v1";

    private ISession Session => accessor.HttpContext?.Session
        ?? throw new InvalidOperationException("The checkout attempt needs an HTTP request with a session.");

    /// <summary>The current attempt's key, starting an attempt if there is none.</summary>
    public async Task<string> KeyAsync(CancellationToken cancellationToken)
    {
        await Session.LoadAsync(cancellationToken);
        if (Session.GetString(SessionKey) is { Length: > 0 } key)
        {
            return key;
        }

        key = Guid.NewGuid().ToString();
        Session.SetString(SessionKey, key);
        await Session.CommitAsync(cancellationToken);
        return key;
    }

    /// <summary>The order is confirmed: the next checkout is a new attempt with a new key.</summary>
    public async Task FinishAsync(CancellationToken cancellationToken)
    {
        await Session.LoadAsync(cancellationToken);
        Session.Remove(SessionKey);
        await Session.CommitAsync(cancellationToken);
    }
}
