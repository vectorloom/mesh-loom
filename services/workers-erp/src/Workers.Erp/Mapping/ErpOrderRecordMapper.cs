using System.Globalization;
using Integration.EventBus.Commands;
using LegacyErp.Contracts;

namespace Workers.Erp.Mapping;

/// <summary>
/// The anti-corruption layer's translation, in one place (Milestone 7b, docs/adr/0030): our
/// <see cref="SubmitOrderToErp"/> command into the legacy ERP's <see cref="SubmitOrderRecordRequest"/>.
/// Every field and every format rule is here, each with its own test; the ERP's conventions come
/// from <see cref="OrderRecordFormat"/>, and nothing of the ERP's naming goes back the other way.
/// <list type="table">
/// <item><term>ORDR_ID</term><description>OrderId, as its 36-character GUID text. Never truncated.</description></item>
/// <item><term>CUST_NM</term><description>CustomerName (the recipient name), trimmed; cut to 40 characters (without splitting a surrogate pair) if longer. Empty is rejected.</description></item>
/// <item><term>TOT_AMT</term><description>TotalAmount with exactly two decimal places. More decimal places, a negative amount or more than 12 digits are rejected, never rounded.</description></item>
/// <item><term>ORDR_DT</term><description>OrderedAtUtc's UTC calendar date, yyyyMMdd, Gregorian whatever the thread's culture.</description></item>
/// <item><term>STAT_CD</term><description>Always CMPL: only completed orders reach the ERP.</description></item>
/// <item><term>(none)</term><description>CustomerId, CompletedAtUtc and Lines: the ERP's record has no field for them.</description></item>
/// </list>
/// A rejection is an <see cref="ErpMappingException"/>: the order can't become a valid ERP record
/// however often it is retried, so the consumer dead-letters it for a person to look at.
/// </summary>
public static class ErpOrderRecordMapper
{
    public static SubmitOrderRecordRequest Map(SubmitOrderToErp command) => new(
        OrderId(command.OrderId),
        CustomerName(command.CustomerName),
        Amount(command.TotalAmount),
        OrderDate(command.OrderedAtUtc),
        OrderRecordFormat.CompletedStatusCode);

    public static string OrderId(Guid orderId) => orderId.ToString("D", CultureInfo.InvariantCulture);

    public static string CustomerName(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new ErpMappingException("The order has no customer name; CUST_NM is required.");
        }

        if (trimmed.Length <= OrderRecordFormat.CustomerNameMaxLength)
        {
            return trimmed;
        }

        // A fixed-width field: keep the first 40 characters, but never half of a surrogate pair.
        var length = OrderRecordFormat.CustomerNameMaxLength;
        if (char.IsHighSurrogate(trimmed[length - 1]))
        {
            length--;
        }

        return trimmed[..length].TrimEnd();
    }

    public static decimal Amount(decimal amount)
    {
        if (amount < 0)
        {
            throw new ErpMappingException($"TOT_AMT can't be negative (the order's total is {amount.ToString(CultureInfo.InvariantCulture)}).");
        }

        if (decimal.Round(amount, OrderRecordFormat.AmountScale) != amount)
        {
            // Money is never rounded silently: the ERP's total would no longer be the order's.
            throw new ErpMappingException($"TOT_AMT allows {OrderRecordFormat.AmountScale} decimal places; the order's total is {amount.ToString(CultureInfo.InvariantCulture)}.");
        }

        // Exactly two decimal places on the wire (100.5 is sent as 100.50): adding 0.00m raises a
        // decimal's scale to 2 without changing its value.
        var scaled = decimal.Round(amount, OrderRecordFormat.AmountScale) + 0.00m;
        if (scaled >= MaxAmount)
        {
            throw new ErpMappingException($"TOT_AMT allows {OrderRecordFormat.AmountPrecision} digits; the order's total is {amount.ToString(CultureInfo.InvariantCulture)}.");
        }

        return scaled;
    }

    /// <summary>The UTC date the order was placed. The ERP's date has no time zone; UTC is the one
    /// every service here records in, so an order placed at 23:30 in New York is the next day's.</summary>
    public static string OrderDate(DateTimeOffset orderedAt) =>
        orderedAt.UtcDateTime.ToString(OrderRecordFormat.DateFormat, CultureInfo.InvariantCulture);

    /// <summary>10^(precision - scale): the smallest amount with too many digits.</summary>
    private static readonly decimal MaxAmount = (decimal)Math.Pow(10, OrderRecordFormat.AmountPrecision - OrderRecordFormat.AmountScale);
}

/// <summary>The command can't become a valid ERP record (a field breaks one of the ERP's rules).</summary>
public sealed class ErpMappingException(string message) : Exception(message);
