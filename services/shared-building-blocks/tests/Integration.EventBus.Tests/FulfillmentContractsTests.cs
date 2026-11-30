using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Integration.EventBus.Commands;
using Integration.EventBus.Replies;

namespace Integration.EventBus.Tests;

/// <summary>The Milestone 4 saga's commands and replies: deterministic CommandIds, queue names,
/// and the wire shape of every reply.</summary>
public class FulfillmentContractsTests
{
    [Fact]
    public void CommandIds_AreDeterministicPerCommandTypeAndOrder()
    {
        var orderId = Guid.NewGuid();

        Assert.Equal(CommandIds.For<ReserveInventory>(orderId), CommandIds.For<ReserveInventory>(orderId));
        Assert.NotEqual(CommandIds.For<ReserveInventory>(orderId), CommandIds.For<ReleaseInventory>(orderId));
        Assert.NotEqual(CommandIds.For<ReserveInventory>(orderId), CommandIds.For<ReserveInventory>(Guid.NewGuid()));
    }

    [Fact]
    public void CommandIds_KeepMilestone3sScheme_ForChargePaymentAndArrangeShipment()
    {
        // Milestone 3's workers derived these the same way, so ids already on the wire (or in a
        // DLQ) still match.
        var orderId = Guid.NewGuid();

        Assert.Equal(new Guid(MD5.HashData(Encoding.UTF8.GetBytes($"ChargePayment:{orderId:N}"))), CommandIds.For<ChargePayment>(orderId));
        Assert.Equal(new Guid(MD5.HashData(Encoding.UTF8.GetBytes($"ArrangeShipment:{orderId:N}"))), CommandIds.For<ArrangeShipment>(orderId));
    }

    [Fact]
    public void CompensationsShareTheirStepsQueue()
    {
        // A release sent after a reserve lands behind it on the same queue.
        Assert.Equal("inventory-queue", ReserveInventory.QueueName);
        Assert.Equal(ReserveInventory.QueueName, ReleaseInventory.QueueName);
        Assert.Equal("payment-queue", ChargePayment.QueueName);
        Assert.Equal(ChargePayment.QueueName, RefundPayment.QueueName);
        Assert.Equal("shipping-queue", ArrangeShipment.QueueName);
        Assert.Equal(ArrangeShipment.QueueName, CancelShipment.QueueName);
        Assert.Equal("fulfillment-replies", FulfillmentReplies.QueueName);
    }

    /// <summary>Milestone 7b: the ERP command has its own queue, and its CommandId follows the same
    /// deterministic scheme, so a re-sent copy carries the first one's id.</summary>
    [Fact]
    public void SubmitOrderToErp_HasItsOwnQueue_AndADeterministicCommandId()
    {
        var orderId = Guid.NewGuid();

        Assert.Equal("erp-queue", SubmitOrderToErp.QueueName);
        Assert.Equal(new Guid(MD5.HashData(Encoding.UTF8.GetBytes($"SubmitOrderToErp:{orderId:N}"))), CommandIds.For<SubmitOrderToErp>(orderId));
        Assert.NotEqual(CommandIds.For<SubmitOrderToErp>(orderId), CommandIds.For<ArrangeShipment>(orderId));
    }

    /// <summary>
    /// The wire shape (camelCase, as MassTransit and the saga's envelope write it), field by field.
    /// Data-minimized like the Event Grid notification: there is no field for a payment token or a
    /// shipping address at all.
    /// </summary>
    [Fact]
    public void SubmitOrderToErp_HasTheDocumentedCamelCaseShape_AndNoTokenOrAddressField()
    {
        var command = NewErpCommand();

        var json = JsonSerializer.Serialize(command, JsonSerializerOptions.Web);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(
            ["commandId", "orderId", "customerId", "customerName", "totalAmount", "orderedAtUtc", "completedAtUtc", "lines"],
            root.EnumerateObject().Select(p => p.Name));
        Assert.Equal(command.CommandId, root.GetProperty("commandId").GetGuid());
        Assert.Equal(command.OrderId, root.GetProperty("orderId").GetGuid());
        Assert.Equal("customer-42", root.GetProperty("customerId").GetString());
        Assert.Equal("Ada Lovelace", root.GetProperty("customerName").GetString());
        Assert.Equal(1234.5m, root.GetProperty("totalAmount").GetDecimal());
        Assert.Equal(command.OrderedAtUtc, root.GetProperty("orderedAtUtc").GetDateTimeOffset());
        Assert.Equal(command.CompletedAtUtc, root.GetProperty("completedAtUtc").GetDateTimeOffset());
        var line = Assert.Single(root.GetProperty("lines").EnumerateArray());
        Assert.Equal(["productId", "quantity", "unitPrice"], line.EnumerateObject().Select(p => p.Name));
        Assert.Equal(3, line.GetProperty("quantity").GetInt32());
        Assert.Equal(411.5m, line.GetProperty("unitPrice").GetDecimal());

        var roundTripped = JsonSerializer.Deserialize<SubmitOrderToErp>(json, JsonSerializerOptions.Web)!;
        Assert.Equal(json, JsonSerializer.Serialize(roundTripped, JsonSerializerOptions.Web));
        Assert.DoesNotContain("token", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("address", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SubmitOrderToErp_LineWithoutAUnitPrice_StillDeserializes()
    {
        // A command built from a saga input started before Milestone 7b has no unit prices.
        var json = """{"productId":"5b0c1b0e-7a0e-4f4e-9d36-1f1e8f6d6a11","quantity":2,"unitPrice":null}""";

        var line = JsonSerializer.Deserialize<SubmitOrderToErpLine>(json, JsonSerializerOptions.Web)!;

        Assert.Equal(2, line.Quantity);
        Assert.Null(line.UnitPrice);
    }

    [Fact]
    public void SubmitOrderToErp_ToString_LeavesOutTheCustomersName()
    {
        var text = NewErpCommand().ToString();

        Assert.DoesNotContain("Ada", text);
        Assert.Contains("customer-42", text);
        Assert.Contains("1 line(s)", text);
    }

    private static SubmitOrderToErp NewErpCommand()
    {
        var orderId = Guid.NewGuid();
        return new SubmitOrderToErp(
            CommandIds.For<SubmitOrderToErp>(orderId),
            orderId,
            "customer-42",
            "Ada Lovelace",
            1234.5m,
            new DateTimeOffset(2026, 11, 30, 23, 59, 58, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 1, 0, 0, 3, TimeSpan.Zero),
            [new SubmitOrderToErpLine(Guid.NewGuid(), 3, 411.5m)]);
    }

    public static TheoryData<IFulfillmentReply> Replies()
    {
        var orderId = Guid.NewGuid();
        var commandId = Guid.NewGuid();
        return new TheoryData<IFulfillmentReply>
        {
            new InventoryReserved(orderId, commandId, Guid.NewGuid()),
            new InventoryReservationFailed(orderId, commandId, "Insufficient stock for one or more lines."),
            new InventoryReleased(orderId, commandId, null, StockReturned: false),
            new PaymentCharged(orderId, commandId, Guid.NewGuid()),
            new PaymentDeclined(orderId, commandId, "Amount 5084.00 USD exceeds the gateway's 5000.00 USD limit."),
            new PaymentRefunded(orderId, commandId, [Guid.NewGuid()]),
            new ShipmentArranged(orderId, commandId, Guid.NewGuid(), "FSC123456789012", new DateOnly(2026, 10, 7)),
            new ShipmentFailed(orderId, commandId, "Rejected by the carrier."),
            new ShipmentCancelled(orderId, commandId, Guid.NewGuid(), CarrierCancelled: true),
            new PaymentDeclined(orderId, commandId, FulfillmentReplies.AlreadyCompensated),
        };
    }

    [Theory]
    [MemberData(nameof(Replies))]
    public void EveryReply_CarriesOrderIdAndCommandId_InCamelCaseJson(IFulfillmentReply reply)
    {
        var json = JsonSerializer.Serialize(reply, reply.GetType(), JsonSerializerOptions.Web);

        using var document = JsonDocument.Parse(json);
        Assert.Equal(reply.OrderId, document.RootElement.GetProperty("orderId").GetGuid());
        Assert.Equal(reply.CommandId, document.RootElement.GetProperty("commandId").GetGuid());

        var roundTripped = JsonSerializer.Deserialize(json, reply.GetType(), JsonSerializerOptions.Web);
        Assert.Equal(JsonSerializer.Serialize(reply, reply.GetType()), JsonSerializer.Serialize(roundTripped, reply.GetType()));
    }
}
