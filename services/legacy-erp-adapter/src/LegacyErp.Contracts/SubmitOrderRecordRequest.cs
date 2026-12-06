using System.Text.Json.Serialization;

namespace LegacyErp.Contracts;

/// <summary>
/// Deliberately old-style flat contract standing in for a legacy ERP's wire format: short cryptic
/// field names, no nesting, and the ERP's own conventions (<see cref="OrderRecordFormat"/>).
/// Workers.Erp, the anti-corruption layer (Milestone 7b), maps our clean SubmitOrderToErp command
/// into it before calling POST /erp/SubmitOrderRecord; nothing of it leaks back into our contracts.
/// <para>
/// The names are pinned with <see cref="JsonPropertyNameAttribute"/>: without them ASP.NET Core's
/// web JSON defaults camel-case "ORDR_ID" to "ordR_ID" in responses (requests were read
/// case-insensitively, so it went unnoticed until Milestone 7b gave the adapter a read endpoint).
/// </para>
/// </summary>
/// <param name="ORDR_ID">The order's id; the ERP's key. At most <see cref="OrderRecordFormat.OrderIdMaxLength"/> characters.</param>
/// <param name="CUST_NM">The customer's name. At most <see cref="OrderRecordFormat.CustomerNameMaxLength"/> characters.</param>
/// <param name="TOT_AMT">The order total, at most <see cref="OrderRecordFormat.AmountScale"/> decimal places.</param>
/// <param name="ORDR_DT">The order date, <see cref="OrderRecordFormat.DateFormat"/>.</param>
/// <param name="STAT_CD">A status code of at most <see cref="OrderRecordFormat.StatusCodeMaxLength"/> characters, e.g. <see cref="OrderRecordFormat.CompletedStatusCode"/>.</param>
public record SubmitOrderRecordRequest(
    [property: JsonPropertyName("ORDR_ID")] string ORDR_ID,
    [property: JsonPropertyName("CUST_NM")] string CUST_NM,
    [property: JsonPropertyName("TOT_AMT")] decimal TOT_AMT,
    [property: JsonPropertyName("ORDR_DT")] string ORDR_DT,
    [property: JsonPropertyName("STAT_CD")] string STAT_CD);

/// <summary>What POST /erp/SubmitOrderRecord answers with a 200: the record as the ERP holds it,
/// and whether this call stored it or replayed it.</summary>
/// <param name="RCPT_CD"><see cref="OrderRecordFormat.ReceiptAccepted"/> when this call stored the
/// record, <see cref="OrderRecordFormat.ReceiptDuplicate"/> when the same record was already there.</param>
public record SubmitOrderRecordResponse(
    [property: JsonPropertyName("ORDR_ID")] string ORDR_ID,
    [property: JsonPropertyName("RCPT_CD")] string RCPT_CD,
    [property: JsonPropertyName("RCRD")] SubmitOrderRecordRequest RCRD);

/// <summary>
/// The ERP's own conventions, which the adapter validates and Workers.Erp's mapping follows. Kept
/// with the contract, because they are part of the ERP's wire format, not of ours.
/// </summary>
public static class OrderRecordFormat
{
    /// <summary>ORDR_DT: a compact date with no time and no time zone.</summary>
    public const string DateFormat = "yyyyMMdd";

    /// <summary>ORDR_ID: room for a GUID in its 36-character form.</summary>
    public const int OrderIdMaxLength = 36;

    /// <summary>CUST_NM: a fixed-width name field.</summary>
    public const int CustomerNameMaxLength = 40;

    /// <summary>STAT_CD: a four-character code.</summary>
    public const int StatusCodeMaxLength = 4;

    /// <summary>TOT_AMT: at most two decimal places...</summary>
    public const int AmountScale = 2;

    /// <summary>...and twelve digits in all.</summary>
    public const int AmountPrecision = 12;

    /// <summary>STAT_CD for an order that was fulfilled.</summary>
    public const string CompletedStatusCode = "CMPL";

    public const string ReceiptAccepted = "ACPT";

    public const string ReceiptDuplicate = "DUPL";
}
