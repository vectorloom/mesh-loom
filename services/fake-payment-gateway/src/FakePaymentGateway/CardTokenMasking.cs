namespace FakePaymentGateway;

/// <summary>
/// docs/coding-standards.md: "Logs never contain full secrets or payment data —
/// FakePaymentGateway logs a masked card token (e.g. last 4 digits only), never the full
/// value." This is the one place the full token is allowed to exist; everywhere else
/// (logs, responses) only the masked form is used.
/// </summary>
public static class CardTokenMasking
{
    public static string Mask(string cardToken)
    {
        if (string.IsNullOrEmpty(cardToken))
        {
            return cardToken;
        }

        return cardToken.Length <= 4
            ? new string('*', cardToken.Length)
            : new string('*', cardToken.Length - 4) + cardToken[^4..];
    }
}
