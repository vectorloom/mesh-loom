using System.Text.RegularExpressions;

namespace BuildingBlocks.Observability;

/// <summary>
/// The telemetry hygiene rules' redaction, the same discipline as the payment-token rule for logs
/// (docs/coding-standards.md: last 4 only), applied to everything telemetry carries. The code
/// never puts these values in telemetry on purpose; this is the net under it, for a value that
/// arrives inside an exception message or a library's attribute.
/// <list type="bullet">
/// <item>Payment-method tokens (<c>pm_...</c>): all but the last 4 characters masked.</item>
/// <item>Card-number-like digit runs (13 to 19 digits, standing alone): all but the last 4 masked.</item>
/// <item>Query strings: every value replaced with "Redacted", keys kept (so
/// <c>/v1/orders?customerId=c-1</c> becomes <c>?customerId=Redacted</c>); the path stays.</item>
/// </list>
/// </summary>
public static partial class TelemetryRedaction
{
    public const string RedactedQueryValue = "Redacted";

    /// <summary>Masks payment tokens and card-number-like digit runs in <paramref name="value"/>;
    /// returns it unchanged (same instance) when there's nothing to mask.</summary>
    public static string Redact(string value)
    {
        if (value.Length < 6)
        {
            return value;
        }

        var masked = PaymentToken().Replace(value, match => MaskAllButLast4(match.Value));
        return CardNumber().Replace(masked, match => MaskAllButLast4(match.Value));
    }

    /// <summary>A URL (or bare query, with or without '?') with every query value replaced by
    /// <see cref="RedactedQueryValue"/>, keys kept. Fragments are dropped.</summary>
    public static string RedactQuery(string urlOrQuery)
    {
        var question = urlOrQuery.IndexOf('?');
        var (head, query) = question >= 0 ? (urlOrQuery[..(question + 1)], urlOrQuery[(question + 1)..]) : (string.Empty, urlOrQuery);
        var hash = query.IndexOf('#');
        if (hash >= 0)
        {
            query = query[..hash];
        }

        if (query.Length == 0)
        {
            return urlOrQuery;
        }

        var parts = query.Split('&').Select(pair =>
        {
            var equals = pair.IndexOf('=');
            return equals < 0 ? pair : pair[..equals] + "=" + RedactedQueryValue;
        });
        return head + string.Join("&", parts);
    }

    private static string MaskAllButLast4(string value) =>
        value.Length <= 4 ? value : new string('*', value.Length - 4) + value[^4..];

    [GeneratedRegex(@"\bpm_[A-Za-z0-9_]{4,}")]
    private static partial Regex PaymentToken();

    // Not inside a hex string (a trace id or hash), which can contain long runs of digits.
    [GeneratedRegex(@"(?<![0-9A-Za-z])[0-9]{13,19}(?![0-9A-Za-z])")]
    private static partial Regex CardNumber();
}
