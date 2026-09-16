namespace LegacyErp.Contracts;

/// <summary>
/// Deliberately old-style flat contract standing in for a legacy ERP's wire format —
/// short cryptic field names, no nesting. A later milestone's anti-corruption layer maps
/// our clean Orders.Contracts shape into this one before calling POST /erp/SubmitOrderRecord.
/// </summary>
public record SubmitOrderRecordRequest(
    string ORDR_ID,
    string CUST_NM,
    decimal TOT_AMT,
    string ORDR_DT,
    string STAT_CD);
