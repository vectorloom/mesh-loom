namespace Orders.Contracts;

/// <summary>
/// Body of GET /v1/internal/orders/{id}/payment-method (Milestone 4b): the order's payment-method
/// token, for Workers.Payment to fetch just before it charges. The token is a gateway reference,
/// not card data, but still sensitive: this is the only response that carries it, it requires the
/// internal key, and nothing logs it unmasked. Its ToString() masks it.
/// </summary>
public sealed record PaymentMethodResponse(Guid OrderId, string PaymentMethodToken)
{
    // The compiler-generated record printer would include the full token.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        var token = PaymentMethodToken;
        var masked = token.Length <= 4 ? new string('*', token.Length) : new string('*', token.Length - 4) + token[^4..];
        builder.Append($"OrderId = {OrderId}, PaymentMethodToken = {masked}");
        return true;
    }
}
