using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LegacyErp.Contracts;
using MeshLoom.Testing;
using Microsoft.AspNetCore.Mvc;

namespace LegacyErp.Tests;

/// <summary>
/// POST /erp/SubmitOrderRecord and GET /erp/OrderRecords/{ORDR_ID} (Milestone 7b): key-protected,
/// idempotent by ORDR_ID (the same record again is a replay, a different one a 409, never an
/// overwrite), the ERP's field rules, the old-style field names on the wire and in the file, and
/// the OrderId log scope.
/// </summary>
public sealed class SubmitOrderRecordTests : IDisposable
{
    private readonly ErpApp _app = new(ErpApp.NewFilePath());

    [Fact]
    public async Task AValidRecord_IsStored_AsOneLine_WithTheOldStyleFieldNames()
    {
        var record = Record();

        using var response = await _app.SubmitAsync(record);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(record.ORDR_ID, body.RootElement.GetProperty("ORDR_ID").GetString());
        Assert.Equal(OrderRecordFormat.ReceiptAccepted, body.RootElement.GetProperty("RCPT_CD").GetString());
        Assert.Equal(record.CUST_NM, body.RootElement.GetProperty("RCRD").GetProperty("CUST_NM").GetString());

        var line = Assert.Single(_app.Lines());
        using var stored = JsonDocument.Parse(line);
        Assert.Equal(
            ["ORDR_ID", "CUST_NM", "TOT_AMT", "ORDR_DT", "STAT_CD"],
            stored.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(record, JsonSerializer.Deserialize<SubmitOrderRecordRequest>(line));
    }

    [Fact]
    public async Task TheSameRecordAgain_ReplaysTheStoredOne_AndAppendsNothing()
    {
        var record = Record();
        (await _app.SubmitAsync(record)).EnsureSuccessStatusCode();

        // 100.5 and 100.50 are the same amount: still the same record.
        using var again = await _app.SubmitAsync(record with { TOT_AMT = 100.50m });

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var replay = (await again.Content.ReadFromJsonAsync<SubmitOrderRecordResponse>())!;
        Assert.Equal(OrderRecordFormat.ReceiptDuplicate, replay.RCPT_CD);
        Assert.Equal(record, replay.RCRD);
        Assert.Single(_app.Lines());
    }

    /// <summary>Whichever record arrives first is the ERP's; the other is refused, both ways round.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADifferentRecordUnderTheSameOrderId_Is409_AndTheFirstStays(bool originalFirst)
    {
        var original = Record();
        var changed = original with { TOT_AMT = 999.99m };
        var (first, second) = originalFirst ? (original, changed) : (changed, original);
        (await _app.SubmitAsync(first)).EnsureSuccessStatusCode();

        using var response = await _app.SubmitAsync(second);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = (await response.Content.ReadFromJsonAsync<ProblemDetails>())!;
        Assert.Equal(409, problem.Status);
        Assert.Contains(first.ORDR_ID, problem.Detail);
        Assert.Equal(first, JsonSerializer.Deserialize<SubmitOrderRecordRequest>(Assert.Single(_app.Lines())));
        Assert.Equal(first, await (await _app.Client().GetAsync($"/erp/OrderRecords/{first.ORDR_ID}")).Content.ReadFromJsonAsync<SubmitOrderRecordRequest>());
    }

    [Fact]
    public async Task ConcurrentSubmissionsOfOneRecord_ResolveToOneLine()
    {
        var record = Record();

        var responses = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => _app.SubmitAsync(record)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var receipts = await Task.WhenAll(responses.Select(r => r.Content.ReadFromJsonAsync<SubmitOrderRecordResponse>()));
        Assert.Single(receipts, r => r!.RCPT_CD == OrderRecordFormat.ReceiptAccepted);
        Assert.Single(_app.Lines());
    }

    [Fact]
    public async Task ConcurrentDifferentRecordsForOneOrderId_StoreExactlyOne_AndRefuseTheOthers()
    {
        var a = Record();
        var b = a with { CUST_NM = "Someone Else" };

        var sent = Enumerable.Range(0, 40).Select(i => i % 2 == 0 ? a : b).ToList();
        var responses = await Task.WhenAll(sent.Select(_app.SubmitAsync));

        var stored = JsonSerializer.Deserialize<SubmitOrderRecordRequest>(Assert.Single(_app.Lines()))!;
        Assert.Contains(stored, new[] { a, b });
        for (var i = 0; i < sent.Count; i++)
        {
            Assert.Equal(sent[i] == stored ? HttpStatusCode.OK : HttpStatusCode.Conflict, responses[i].StatusCode);
        }
    }

    [Fact]
    public async Task ARecord_CanBeReadBack_AndAnUnknownOneIs404()
    {
        var record = Record();
        (await _app.SubmitAsync(record)).EnsureSuccessStatusCode();

        using var found = await _app.Client().GetAsync($"/erp/OrderRecords/{record.ORDR_ID}");
        using var missing = await _app.Client().GetAsync($"/erp/OrderRecords/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
        using (var body = JsonDocument.Parse(await found.Content.ReadAsStringAsync()))
        {
            Assert.Equal(record.ORDR_ID, body.RootElement.GetProperty("ORDR_ID").GetString());
            Assert.Equal(record.ORDR_DT, body.RootElement.GetProperty("ORDR_DT").GetString());
        }

        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("application/problem+json", missing.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task WithoutTheKey_BothEndpointsAre401_AndNothingIsStored()
    {
        var record = Record();
        var noKey = _app.ClientWithoutKey();
        var wrongKey = _app.ClientWithoutKey();
        wrongKey.DefaultRequestHeaders.Add(BuildingBlocks.ServiceAuth.InternalServiceAuthDefaults.HeaderName, "not-the-key");

        Assert.Equal(HttpStatusCode.Unauthorized, (await noKey.PostAsJsonAsync("/erp/SubmitOrderRecord", record)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrongKey.PostAsJsonAsync("/erp/SubmitOrderRecord", record)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await noKey.GetAsync($"/erp/OrderRecords/{record.ORDR_ID}")).StatusCode);
        Assert.Empty(_app.Lines());
        Assert.Equal(HttpStatusCode.OK, (await noKey.GetAsync("/health")).StatusCode);
    }

    public static TheoryData<string, SubmitOrderRecordRequest> InvalidRecords() => new()
    {
        { "no ORDR_ID", Record() with { ORDR_ID = string.Empty } },
        { "ORDR_ID over 36", Record() with { ORDR_ID = new string('1', 37) } },
        { "no CUST_NM", Record() with { CUST_NM = " " } },
        { "CUST_NM over 40", Record() with { CUST_NM = new string('A', 41) } },
        { "negative TOT_AMT", Record() with { TOT_AMT = -0.01m } },
        { "TOT_AMT with 3 decimals", Record() with { TOT_AMT = 10.005m } },
        { "TOT_AMT over 12 digits", Record() with { TOT_AMT = 12345678901.00m } },
        { "ORDR_DT with dashes", Record() with { ORDR_DT = "2026-11-30" } },
        { "ORDR_DT not a date", Record() with { ORDR_DT = "20261331" } },
        { "no STAT_CD", Record() with { STAT_CD = string.Empty } },
        { "STAT_CD over 4", Record() with { STAT_CD = "CMPLT" } },
    };

    [Theory]
    [MemberData(nameof(InvalidRecords))]
    public async Task ARecordBreakingAnErpRule_Is400_AndNotStored(string rule, SubmitOrderRecordRequest record)
    {
        using var response = await _app.SubmitAsync(record);

        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{rule}: {response.StatusCode}");
        Assert.Empty(_app.Lines());
    }

    [Fact]
    public async Task Swagger_AdvertisesTheInternalKey_OnBothErpEndpoints()
    {
        using var document = JsonDocument.Parse(await _app.ClientWithoutKey().GetStringAsync("/swagger/v1/swagger.json"));
        var paths = document.RootElement.GetProperty("paths");

        Assert.True(paths.GetProperty("/erp/SubmitOrderRecord").GetProperty("post").TryGetProperty("security", out _));
        Assert.True(paths.GetProperty("/erp/OrderRecords/{ordrId}").GetProperty("get").TryGetProperty("security", out _));
        Assert.True(document.RootElement.GetProperty("components").GetProperty("securitySchemes").TryGetProperty("InternalApiKey", out _));
    }

    /// <summary>ORDR_ID is our OrderId, so the adapter's lines are found by Seq's OrderId search,
    /// as FakeShippingCarrier's are through its OrderReference; the customer's name isn't logged.</summary>
    [Fact]
    public async Task ARecordWhoseOrderIdIsAGuid_IsLoggedUnderThatOrderId_WithoutTheCustomersName()
    {
        var orderId = Guid.NewGuid();
        var record = Record() with { ORDR_ID = orderId.ToString() };

        (await _app.SubmitAsync(record)).EnsureSuccessStatusCode();
        (await _app.SubmitAsync(record)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await _app.SubmitAsync(record with { STAT_CD = "OPEN" })).StatusCode);

        var lines = _app.Logs.Events.Where(e => e.Properties.TryGetValue("OrderRecordId", out var id) && id.ToString().Contains(orderId.ToString())).ToList();
        Assert.Equal(3, lines.Count); // stored, replayed, refused
        Assert.All(lines, line => Assert.Equal(orderId, LogEventCapture.OrderIdOf(line)));
        Assert.DoesNotContain(_app.Logs.Events, e => e.RenderMessage().Contains(record.CUST_NM) || e.Properties.Values.Any(v => v.ToString().Contains(record.CUST_NM)));
    }

    [Fact]
    public async Task ARecordWhoseOrderIdIsNotAGuid_IsStored_WithoutAnOrderIdScope()
    {
        var record = Record() with { ORDR_ID = "ORD-1001" };

        (await _app.SubmitAsync(record)).EnsureSuccessStatusCode();

        var line = Assert.Single(_app.Logs.Written("Stored order record"));
        Assert.Null(LogEventCapture.OrderIdOf(line));
    }

    public void Dispose()
    {
        _app.Dispose();
        File.Delete(_app.FilePath);
    }

    internal static SubmitOrderRecordRequest Record() =>
        new(Guid.NewGuid().ToString(), "Ada Lovelace", 100.5m, "20261130", OrderRecordFormat.CompletedStatusCode);
}
