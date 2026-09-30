using System.Text.Json;
using Integration.EventBus.Events;

namespace Integration.EventBus.Tests;

/// <summary>
/// docs/coding-standards.md ("Event schema versioning"): OrderPlaced only changes additively,
/// so a payload produced before Milestone 3a's optional fields existed must still deserialize.
/// Also pins down that the payment token those fields added never prints in full.
/// </summary>
public class OrderPlacedTests
{
    [Fact]
    public void PreMilestone3aPayload_DeserializesWithNewFieldsNull()
    {
        const string legacyJson = """
            {
              "eventId": "7f1e3c1a-7f7b-4d0e-9d2b-5d7a0e0c1a11",
              "occurredAtUtc": "2026-09-21T15:29:26+00:00",
              "orderId": "0b8f3f7c-5a2e-4e8d-a9c2-2c7b8f1d9e22",
              "customerId": "customer-1",
              "totalAmount": 42.00,
              "items": []
            }
            """;

        var orderPlaced = JsonSerializer.Deserialize<OrderPlaced>(legacyJson, JsonSerializerOptions.Web);

        Assert.NotNull(orderPlaced);
        Assert.Equal("customer-1", orderPlaced!.CustomerId);
        Assert.Null(orderPlaced.PaymentMethodToken);
        Assert.Null(orderPlaced.RecipientName);
        Assert.Null(orderPlaced.ShippingAddress);
    }

    [Fact]
    public void ToString_MasksPaymentMethodToken()
    {
        var orderPlaced = new OrderPlaced(
            Guid.NewGuid(), DateTimeOffset.UtcNow, Guid.NewGuid(), "customer-1", 42m, [],
            PaymentMethodToken: "pm_card_visa_4242", RecipientName: "Ada Lovelace", ShippingAddress: "1 Analytical Engine Way");

        var text = orderPlaced.ToString();

        Assert.DoesNotContain("pm_card_visa_4242", text);
        Assert.Contains("*************4242", text);
        Assert.Contains("Ada Lovelace", text);
    }

    [Fact]
    public void ChargePayment_ToString_MasksPaymentMethodToken()
    {
        var command = new Integration.EventBus.Commands.ChargePayment(
            Guid.NewGuid(), Guid.NewGuid(), 42m, "pm_card_visa_4242", "Ada Lovelace", "1 Analytical Engine Way");

        var text = command.ToString();

        Assert.DoesNotContain("pm_card_visa_4242", text);
        Assert.Contains("*************4242", text);
        Assert.Contains("Ada Lovelace", text);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("abc", "***")]
    [InlineData("4242", "****")]
    [InlineData("pm_4242", "***4242")]
    public void Mask_KeepsOnlyLastFour(string? token, string? expected)
    {
        Assert.Equal(expected, PaymentMethodTokenMasking.Mask(token));
    }
}
