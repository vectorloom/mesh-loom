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
