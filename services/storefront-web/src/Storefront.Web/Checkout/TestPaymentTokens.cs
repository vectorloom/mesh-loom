using Storefront.Web.Api;

namespace Storefront.Web.Checkout;

/// <summary>
/// The only payment methods the checkout accepts: clearly fake test tokens, picked from a list,
/// never a card-number field. They stand in for the payment-method id a real payment provider's
/// client-side widget would hand back. FakePaymentGateway decides by amount (over 5000 always
/// declines; its random declines are off in compose), so the token chosen doesn't drive outcomes.
/// </summary>
public static class TestPaymentTokens
{
    public static readonly IReadOnlyList<PaymentOption> Options =
    [
        new("pm_test_visa", "Test Visa (pm_test_visa)"),
        new("pm_test_mastercard", "Test Mastercard (pm_test_mastercard)"),
        new("pm_test_amex", "Test American Express (pm_test_amex)"),
    ];

    public static bool IsAllowed(string? token) => token is not null && Options.Any(o => o.Token == token);

    /// <summary>The token as every log line shows it: all but the last 4 characters starred (the
    /// rule FakePaymentGateway and the workers use).</summary>
    public static string Mask(string? token) =>
        string.IsNullOrEmpty(token) ? string.Empty
        : token.Length <= 4 ? new string('*', token.Length)
        : new string('*', token.Length - 4) + token[^4..];
}
