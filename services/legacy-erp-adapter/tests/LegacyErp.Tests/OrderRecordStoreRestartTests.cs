using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LegacyErp.Contracts;

namespace LegacyErp.Tests;

/// <summary>
/// Idempotency survives a restart (Milestone 7b): the index is rebuilt from the JSON-lines file
/// when the adapter starts, so a replay after a restart is still a replay and a conflicting record
/// is still refused. Two app instances on one file stand for before and after.
/// </summary>
public sealed class OrderRecordStoreRestartTests : IDisposable
{
    private readonly string _filePath = ErpApp.NewFilePath();

    [Fact]
    public async Task AfterARestart_TheSameRecordIsReplayed_ADifferentOneRefused_AndTheRecordReadable()
    {
        var record = SubmitOrderRecordTests.Record();
        using (var before = new ErpApp(_filePath))
        {
            Assert.Equal(HttpStatusCode.OK, (await before.SubmitAsync(record)).StatusCode);
        }

        using var after = new ErpApp(_filePath);
        using var replay = await after.SubmitAsync(record);
        using var conflict = await after.SubmitAsync(record with { CUST_NM = "Changed" });
        using var read = await after.Client().GetAsync($"/erp/OrderRecords/{record.ORDR_ID}");

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(OrderRecordFormat.ReceiptDuplicate, (await replay.Content.ReadFromJsonAsync<SubmitOrderRecordResponse>())!.RCPT_CD);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(record, await read.Content.ReadFromJsonAsync<SubmitOrderRecordRequest>());
        Assert.Single(after.Lines());
    }

    /// <summary>
    /// A file written before 7b (append-only, so it can repeat an ORDR_ID) or after a crash (a torn
    /// last line) still loads: the first record for an ORDR_ID is the ERP's, unreadable lines are
    /// skipped with a warning.
    /// </summary>
    [Fact]
    public async Task AFileWithARepeatedOrderIdAndATornLine_Loads_KeepingTheFirstRecord()
    {
        var first = SubmitOrderRecordTests.Record();
        var later = first with { TOT_AMT = 1m };
        File.WriteAllLines(_filePath, [JsonSerializer.Serialize(first), JsonSerializer.Serialize(later), "{\"ORDR_ID\":\"torn"]);

        using var app = new ErpApp(_filePath);
        using var read = await app.Client().GetAsync($"/erp/OrderRecords/{first.ORDR_ID}");
        using var replay = await app.SubmitAsync(first);

        Assert.Equal(first, await read.Content.ReadFromJsonAsync<SubmitOrderRecordRequest>());
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(3, File.ReadAllLines(_filePath).Length); // nothing appended
        Assert.Contains(app.Logs.Events, e => e.MessageTemplate.Text.StartsWith("Skipped unreadable line", StringComparison.Ordinal));
        Assert.Contains(app.Logs.Events, e => e.MessageTemplate.Text.Contains("keeping the first record", StringComparison.Ordinal));
    }

    public void Dispose() => File.Delete(_filePath);
}
