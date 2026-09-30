namespace Integration.EventBus.Events;

/// <summary>
/// docs/coding-standards.md: "Logs never contain full secrets or payment data". Same rule as
/// FakePaymentGateway's CardTokenMasking (last 4 visible, everything else '*'), shared here so
/// every producer/consumer of <see cref="OrderPlaced"/>'s PaymentMethodToken masks it the same way.
/// </summary>
public static class PaymentMethodTokenMasking
{
    public static string? Mask(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return token;
        }

        return token.Length <= 4
            ? new string('*', token.Length)
            : new string('*', token.Length - 4) + token[^4..];
    }
}
