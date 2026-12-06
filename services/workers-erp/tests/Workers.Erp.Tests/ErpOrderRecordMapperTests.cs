using System.Globalization;
using System.Text.Json;
using Integration.EventBus.Commands;
using LegacyErp.Contracts;
using Workers.Erp.Mapping;

namespace Workers.Erp.Tests;

/// <summary>
/// The anti-corruption layer's mapping, one test per rule (the table in
/// docs/architecture.md section 20 and on <see cref="ErpOrderRecordMapper"/>).
/// </summary>
public sealed class ErpOrderRecordMapperTests
{
    [Fact]
    public void OrdrId_IsTheOrderId_AsIts36CharacterGuidText()
    {
        var orderId = Guid.Parse("7D1C4B52-0D8F-4F31-9A8E-1E6B2F0C9A01");

        var record = ErpOrderRecordMapper.Map(Command() with { OrderId = orderId });

        Assert.Equal("7d1c4b52-0d8f-4f31-9a8e-1e6b2f0c9a01", record.ORDR_ID);
        Assert.Equal(OrderRecordFormat.OrderIdMaxLength, record.ORDR_ID.Length);
    }

    [Fact]
    public void CustNm_IsTheCustomerName_Trimmed()
    {
        Assert.Equal("Ada Lovelace", ErpOrderRecordMapper.Map(Command() with { CustomerName = "  Ada Lovelace \t" }).CUST_NM);
    }

    [Fact]
    public void CustNm_OfExactly40Characters_IsKeptWhole()
    {
        var name = new string('A', 40);

        Assert.Equal(name, ErpOrderRecordMapper.Map(Command() with { CustomerName = name }).CUST_NM);
    }

    [Fact]
    public void CustNm_LongerThan40Characters_IsCutTo40()
    {
        // Orders.Api allows 200 characters; the ERP's field holds 40. A display name is cut, not
        // rejected: rejecting would dead-letter a valid order over its name's length.
        var name = "Augusta Ada King-Noel, Countess of Lovelace";

        var mapped = ErpOrderRecordMapper.Map(Command() with { CustomerName = name }).CUST_NM;

        Assert.Equal(name[..40], mapped);
        Assert.Equal(OrderRecordFormat.CustomerNameMaxLength, mapped.Length);
    }

    [Fact]
    public void CustNm_IsNeverCutInsideASurrogatePair_OrLeftEndingInSpace()
    {
        var emoji = "\U0001F600"; // two UTF-16 code units
        var name = new string('A', 39) + emoji + "B";
        var spaced = new string('A', 39) + " B";

        Assert.Equal(new string('A', 39), ErpOrderRecordMapper.Map(Command() with { CustomerName = name }).CUST_NM);
        Assert.Equal(new string('A', 39), ErpOrderRecordMapper.Map(Command() with { CustomerName = spaced }).CUST_NM);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void CustNm_Empty_IsRejected(string name)
    {
        var ex = Assert.Throws<ErpMappingException>(() => ErpOrderRecordMapper.Map(Command() with { CustomerName = name }));

        Assert.Contains("CUST_NM", ex.Message);
    }

    [Theory]
    [InlineData("100", "100.00")]
    [InlineData("100.5", "100.50")]
    [InlineData("100.50", "100.50")]
    [InlineData("10.000", "10.00")]
    [InlineData("0", "0.00")]
    [InlineData("9999999999.99", "9999999999.99")]
    public void TotAmt_HasExactlyTwoDecimalPlaces(string total, string expected)
    {
        var amount = ErpOrderRecordMapper.Map(Command() with { TotalAmount = decimal.Parse(total, CultureInfo.InvariantCulture) }).TOT_AMT;

        Assert.Equal(expected, amount.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void TotAmt_IsWrittenCultureInvariant_WhateverTheThreadsCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE"); // decimal comma
        try
        {
            var json = JsonSerializer.Serialize(ErpOrderRecordMapper.Map(Command() with { TotalAmount = 1234.5m }));

            Assert.Contains("\"TOT_AMT\":1234.50", json);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("10.005")]
    [InlineData("0.001")]
    public void TotAmt_WithMoreThanTwoDecimalPlaces_IsRejected_NeverRounded(string total)
    {
        var ex = Assert.Throws<ErpMappingException>(() => ErpOrderRecordMapper.Map(Command() with { TotalAmount = decimal.Parse(total, CultureInfo.InvariantCulture) }));

        Assert.Contains("decimal places", ex.Message);
    }

    [Fact]
    public void TotAmt_Negative_IsRejected()
    {
        Assert.Throws<ErpMappingException>(() => ErpOrderRecordMapper.Map(Command() with { TotalAmount = -0.01m }));
    }

    [Fact]
    public void TotAmt_WithMoreThanTwelveDigits_IsRejected()
    {
        var ex = Assert.Throws<ErpMappingException>(() => ErpOrderRecordMapper.Map(Command() with { TotalAmount = 10_000_000_000m }));

        Assert.Contains("12 digits", ex.Message);
    }

    [Fact]
    public void OrdrDt_IsTheOrderDate_AsYyyyMMdd()
    {
        var record = ErpOrderRecordMapper.Map(Command() with { OrderedAtUtc = new DateTimeOffset(2026, 3, 7, 9, 15, 0, TimeSpan.Zero) });

        Assert.Equal("20260307", record.ORDR_DT);
    }

    [Fact]
    public void OrdrDt_IsTheUtcDate_NotTheLocalOne()
    {
        // 23:30 in New York on 30 November is 04:30 UTC on 1 December.
        var record = ErpOrderRecordMapper.Map(Command() with { OrderedAtUtc = new DateTimeOffset(2026, 11, 30, 23, 30, 0, TimeSpan.FromHours(-5)) });

        Assert.Equal("20261201", record.ORDR_DT);
    }

    [Fact]
    public void OrdrDt_IsGregorian_WhateverTheThreadsCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("th-TH"); // Thai Buddhist calendar: 2026 is 2569
        try
        {
            Assert.Equal("20261130", ErpOrderRecordMapper.Map(Command()).ORDR_DT);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void StatCd_IsAlwaysTheCompletedCode()
    {
        Assert.Equal("CMPL", ErpOrderRecordMapper.Map(Command()).STAT_CD);
    }

    /// <summary>
    /// The ERP's record has no field for them. That also keeps a resend idempotent: a command
    /// rebuilt with a different completion time (or lines) maps to the same record, which the
    /// adapter replays instead of refusing.
    /// </summary>
    [Fact]
    public void CustomerIdCompletedAtAndLines_AreNotMapped()
    {
        var command = Command();
        var other = command with
        {
            CustomerId = "someone-else",
            CompletedAtUtc = command.CompletedAtUtc.AddHours(3),
            Lines = [],
        };

        Assert.Equal(ErpOrderRecordMapper.Map(command), ErpOrderRecordMapper.Map(other));
    }

    [Fact]
    public void TheRecord_KeepsTheErpsFieldNames_OnTheWire()
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ErpOrderRecordMapper.Map(Command()), JsonSerializerOptions.Web));

        Assert.Equal(["ORDR_ID", "CUST_NM", "TOT_AMT", "ORDR_DT", "STAT_CD"], json.RootElement.EnumerateObject().Select(p => p.Name));
    }

    internal static SubmitOrderToErp Command()
    {
        var orderId = Guid.NewGuid();
        return new SubmitOrderToErp(
            CommandIds.For<SubmitOrderToErp>(orderId),
            orderId,
            "customer-7",
            "Ada Lovelace",
            59.97m,
            new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 11, 30, 12, 0, 4, TimeSpan.Zero),
            [new SubmitOrderToErpLine(Guid.NewGuid(), 3, 19.99m)]);
    }
}
