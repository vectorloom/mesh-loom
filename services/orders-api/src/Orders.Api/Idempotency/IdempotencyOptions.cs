using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orders.Contracts;
using Orders.Infrastructure.Idempotency;

namespace Orders.Api.Idempotency;

/// <summary>Milestone 6b: the Idempotency-Key header on POST /v1/orders (section "Idempotency").</summary>
public sealed partial class IdempotencyOptions
{
    public const string SectionName = "Idempotency";

    public const string HeaderName = "Idempotency-Key";

    /// <summary>Set to "true" on a replayed response.</summary>
    public const string ReplayedHeaderName = "Idempotent-Replayed";

    /// <summary>The characters a key may use: letters, digits and - _ . : (a UUID, a ULID or a
    /// "checkout:1234" style key all fit), 1 to <see cref="IdempotencyRecord.MaxKeyLength"/> of them.</summary>
    public const string AllowedPattern = "^[A-Za-z0-9._:-]{1,64}$";

    public const string Rule = "1 to 64 characters: letters, digits, '-', '_', '.' and ':'.";

    /// <summary>How long a key is remembered after its order was placed (default 24 h).</summary>
    public TimeSpan KeyLifetime { get; set; } = TimeSpan.FromHours(24);

    /// <summary>How often IdempotencyKeyCleanupService deletes expired keys (default 1 h).</summary>
    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromHours(1);

    public static bool IsValidKey(string key) => KeyPattern().IsMatch(key);

    [GeneratedRegex(AllowedPattern, RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();
}

/// <summary>
/// The fingerprint of a create-order request: SHA-256 over a canonical JSON form of the bound
/// request, so whitespace, property order, letter case of property names and a number's scale
/// (10 vs 10.00) in the raw body don't matter, while every value does (line order included).
/// </summary>
public static class RequestFingerprint
{
    public static string Of(CreateOrderRequest request)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("customerId", request.CustomerId);
            json.WriteStartArray("items");
            foreach (var item in request.Items)
            {
                json.WriteStartObject();
                json.WriteString("productId", item.ProductId.ToString("D"));
                json.WriteNumber("quantity", item.Quantity);
                // G29 drops trailing zeros, so 10, 10.0 and 10.00 hash alike (they are the same
                // price under the exact comparison OrderPricing uses).
                json.WriteString("unitPrice", item.UnitPrice.ToString("G29", System.Globalization.CultureInfo.InvariantCulture));
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteString("paymentMethodToken", request.PaymentMethodToken);
            json.WriteStartObject("shipping");
            json.WriteString("recipientName", request.Shipping.RecipientName);
            json.WriteString("address", request.Shipping.Address);
            json.WriteEndObject();
            json.WriteEndObject();
        }

        return Convert.ToHexString(SHA256.HashData(buffer.ToArray()));
    }
}
