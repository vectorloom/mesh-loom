using System.Net;
using System.Text.Json;
using BuildingBlocks.Messaging.Workers;
using Integration.EventBus.Commands;
using LegacyErp.Contracts;
using MassTransit;
using MeshLoom.Testing;
using MeshLoom.Testing.Workers;
using Workers.Erp.Consumers;

namespace Workers.Erp.Tests;

/// <summary>
/// SubmitOrderToErpConsumer through its real middleware and HttpClient pipeline (see
/// <see cref="WorkerTestHost"/>), against a stub LegacyErp.Adapter: what it sends, with which key,
/// what completes a message, what dead-letters it and when, and that it never replies.
/// </summary>
public sealed class SubmitOrderToErpConsumerTests
{
    [Fact]
    public async Task ACompletedOrder_IsPostedToTheErp_FieldByField_WithTheKey()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = ErpOrderRecordMapperTests.Command() with { CustomerName = "  Grace Hopper ", TotalAmount = 1234.5m };
        host.Erp.Respond = (request, _, _) => Task.FromResult(Accepted(request));

        await host.DeliverAsync(command);

        var post = Assert.Single(host.Erp.Requests);
        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.Equal("/erp/SubmitOrderRecord", post.Path);
        Assert.Equal(WorkerTestSettings.ApiKey, post.ApiKey);
        using var body = JsonDocument.Parse(post.Body);
        var root = body.RootElement;
        Assert.Equal(["ORDR_ID", "CUST_NM", "TOT_AMT", "ORDR_DT", "STAT_CD"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal(command.OrderId.ToString(), root.GetProperty("ORDR_ID").GetString());
        Assert.Equal("Grace Hopper", root.GetProperty("CUST_NM").GetString());
        Assert.Equal("1234.50", root.GetProperty("TOT_AMT").GetRawText());
        Assert.Equal("20261130", root.GetProperty("ORDR_DT").GetString());
        Assert.Equal("CMPL", root.GetProperty("STAT_CD").GetString());

        Assert.Contains(host.Logs.Entries, e => e.EventId == ErpLogEvents.OrderRecordedInErp);
        Assert.Empty(Faults(host));
        Assert.Empty(DeadLettered(host));
    }

    /// <summary>Fire-and-forget: the saga isn't waiting, so nothing is sent back, ever.</summary>
    [Fact]
    public async Task NoReplyIsSent()
    {
        await using var host = await WorkerTestHost.StartAsync();
        host.Erp.Respond = (request, _, _) => Task.FromResult(Accepted(request));

        await host.DeliverAsync(ErpOrderRecordMapperTests.Command());

        Assert.Empty(host.Harness.Sent.Select<object>(m => m.MessageType != typeof(SubmitOrderToErp)).ToList());
    }

    /// <summary>A redelivered or resubmitted command maps to the same body; the ERP replays its
    /// record (200, DUPL), and that completes the message too.</summary>
    [Fact]
    public async Task ARedeliveredCommand_SendsTheSameBody_AndAReplayCompletes()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = ErpOrderRecordMapperTests.Command();
        host.Erp.Respond = (request, call, _) => Task.FromResult(call == 1 ? Accepted(request) : Duplicate(request));

        await host.SendAsync(command);
        await host.SendAsync(command);
        await host.Harness.InactivityTask;

        Assert.Equal(2, host.Erp.Requests.Count);
        Assert.Single(host.Erp.Requests.Select(r => r.Body).Distinct());
        Assert.Contains(host.Logs.Entries, e => e.EventId == ErpLogEvents.OrderAlreadyInErp);
        Assert.Empty(Faults(host));
        Assert.Empty(DeadLettered(host));
    }

    /// <summary>A 409 means the ERP holds a different record for the order: our mapping changed or
    /// the data diverged. Not transient, so no retry and no redelivery: dead-lettered at once,
    /// with the alert, for a person to look at.</summary>
    [Fact]
    public async Task A409_IsDeadLetteredAtOnce_WithoutRetryOrRedelivery()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = ErpOrderRecordMapperTests.Command();
        host.Erp.Respond = (_, _, _) => Task.FromResult(StubApiHandler.Json(
            HttpStatusCode.Conflict,
            new { title = "A different order record already exists for this ORDR_ID.", status = 409 }));

        await host.DeliverAsync(command);

        Assert.Single(host.Erp.Requests);
        Assert.Single(Faults(host));
        var alert = Assert.Single(DeadLettered(host));
        Assert.Contains(command.OrderId.ToString(), alert.Message);
        Assert.Contains("erp-queue", alert.Message);
        Assert.Contains(nameof(NonTransientDownstreamException), alert.Message);
        Assert.Contains("0 delayed redeliveries", alert.Message);
        Assert.Contains("409", alert.Exception!.Message);
    }

    /// <summary>A command the mapping can't turn into a valid ERP record is dead-lettered the same
    /// way, without calling the adapter.</summary>
    [Fact]
    public async Task ACommandThatCannotBeMapped_IsDeadLetteredAtOnce_WithoutCallingTheErp()
    {
        await using var host = await WorkerTestHost.StartAsync();

        await host.DeliverAsync(ErpOrderRecordMapperTests.Command() with { TotalAmount = 10.005m });

        Assert.Empty(host.Erp.Requests);
        var alert = Assert.Single(DeadLettered(host));
        Assert.Contains(nameof(NonTransientDownstreamException), alert.Message);
        Assert.Contains("can't be mapped", alert.Exception!.Message);
    }

    [Fact]
    public async Task APersistent503_IsDeadLetteredOnce_AfterRetriesAndDelayedRedeliveries()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = ErpOrderRecordMapperTests.Command();
        host.Erp.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        await host.DeliverAsync(command);
        await host.Logs.WaitForDeadLetterAsync();

        var deliveries = 1 + WorkerTestSettings.DelayedRedeliveryIntervals.Length;
        var messageAttempts = 1 + WorkerConsumerPipeline.RetryLimit;
        Assert.Equal(deliveries * messageAttempts * (1 + WorkerTestSettings.HttpMaxRetryAttempts), host.Erp.Requests.Count);
        Assert.All(host.Erp.Requests, r => Assert.Equal(WorkerTestSettings.ApiKey, r.ApiKey));
        Assert.Single(host.Erp.Requests.Select(r => r.Body).Distinct());

        var alert = Assert.Single(DeadLettered(host));
        Assert.Contains(command.OrderId.ToString(), alert.Message);
        Assert.Contains(nameof(HttpRequestException), alert.Message);
        Assert.Contains($"{WorkerTestSettings.DelayedRedeliveryIntervals.Length} delayed redeliveries", alert.Message);
    }

    [Fact]
    public async Task AFailureThatClearsAfterTheFirstDelayedRedelivery_Succeeds_WithoutMessageDeadLettered()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var callsInFirstDelivery = (1 + WorkerConsumerPipeline.RetryLimit) * (1 + WorkerTestSettings.HttpMaxRetryAttempts);
        host.Erp.Respond = (request, call, _) => Task.FromResult(call <= callsInFirstDelivery
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Accepted(request));

        await host.DeliverAsync(ErpOrderRecordMapperTests.Command());

        Assert.Equal(callsInFirstDelivery + 1, host.Erp.Requests.Count);
        Assert.Contains(host.Logs.Entries, e => e.EventId == ErpLogEvents.OrderRecordedInErp);
        Assert.Empty(DeadLettered(host));
    }

    [Fact]
    public async Task LogScopeCarriesTheOrderId_AndTheConsumeSpanItsOrderIdTag()
    {
        using var spans = new ActivityCapture("MassTransit");
        await using var host = await WorkerTestHost.StartAsync();
        var command = ErpOrderRecordMapperTests.Command();
        host.Erp.Respond = (request, _, _) => Task.FromResult(Accepted(request));

        await host.DeliverAsync(command);

        var consumerLines = host.Logs.Entries.Where(e => e.Category == typeof(SubmitOrderToErpConsumer).FullName).ToList();
        Assert.NotEmpty(consumerLines);
        Assert.All(consumerLines, e => Assert.Equal(command.OrderId, e.ScopeValue("OrderId")));
        Assert.Contains(spans.Stopped, s => s.Kind == System.Diagnostics.ActivityKind.Consumer && s.GetTagItem("order.id") as string == command.OrderId.ToString());
    }

    /// <summary>The customer's name goes to the ERP, not to the logs.</summary>
    [Fact]
    public async Task TheCustomersName_IsNeverLogged()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var command = ErpOrderRecordMapperTests.Command() with { CustomerName = "Hedy Lamarr" };
        host.Erp.Respond = (request, _, _) => Task.FromResult(Accepted(request));

        await host.DeliverAsync(command);

        Assert.DoesNotContain(host.Logs.Entries, e => e.AllText.Contains("Hedy"));
    }

    private static HttpResponseMessage Accepted(RecordedRequest request) => Receipt(request, OrderRecordFormat.ReceiptAccepted);

    private static HttpResponseMessage Duplicate(RecordedRequest request) => Receipt(request, OrderRecordFormat.ReceiptDuplicate);

    private static HttpResponseMessage Receipt(RecordedRequest request, string code)
    {
        var record = JsonSerializer.Deserialize<SubmitOrderRecordRequest>(request.Body)!;
        return StubApiHandler.Json(HttpStatusCode.OK, new SubmitOrderRecordResponse(record.ORDR_ID, code, record));
    }

    private static List<MassTransit.Testing.IReceivedMessage<SubmitOrderToErp>> Faults(WorkerTestHost host) =>
        host.Harness.Consumed.Select<SubmitOrderToErp>(m => m.Exception is not null).ToList();

    private static List<LogEntry> DeadLettered(WorkerTestHost host) =>
        host.Logs.Entries.Where(e => e.EventId == MessagingLogEvents.MessageDeadLettered).ToList();
}
