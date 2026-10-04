using System.Text.Json;
using Integration.EventBus.Commands;
using OrderFulfillment.Orchestrator.Messaging;

namespace OrderFulfillment.Tests;

public sealed class MassTransitEnvelopeTests
{
    [Fact]
    public void MessageType_IsMassTransitsUrn()
    {
        Assert.Equal("urn:message:Integration.EventBus.Commands:ChargePayment", MassTransitEnvelope.MessageTypeOf<ChargePayment>());
    }

    [Fact]
    public void Create_ThenRead_RoundTrips()
    {
        var orderId = Guid.NewGuid();
        var command = new ArrangeShipment(Guid.NewGuid(), orderId, "Ada", "1 Way");

        var message = MassTransitEnvelope.Create(command, "shipping-queue", orderId, command.CommandId, DateTimeOffset.UtcNow);

        Assert.Equal(MassTransitEnvelope.ContentType, message.ContentType);
        Assert.Equal(command.CommandId.ToString(), message.MessageId);
        Assert.Equal(orderId.ToString(), message.CorrelationId);

        var envelope = MassTransitEnvelope.Read(message.Body);
        Assert.True(envelope.Is<ArrangeShipment>());
        Assert.False(envelope.Is<ChargePayment>());
        Assert.Equal(command.CommandId, envelope.MessageId);
        Assert.Equal(orderId, envelope.CorrelationId);
        Assert.Equal(command, envelope.MessageAs<ArrangeShipment>());
    }

    [Fact]
    public void Create_WritesCamelCaseLikeMassTransit()
    {
        var command = new ArrangeShipment(Guid.NewGuid(), Guid.NewGuid(), "Ada", "1 Way");

        var body = MassTransitEnvelope.Create(command, "shipping-queue", command.OrderId, command.CommandId, DateTimeOffset.UtcNow).Body;

        using var json = JsonDocument.Parse(body.ToString());
        Assert.Equal("Ada", json.RootElement.GetProperty("message").GetProperty("recipientName").GetString());
        Assert.Equal("sb://servicebus-emulator/shipping-queue", json.RootElement.GetProperty("destinationAddress").GetString());
    }

    [Fact]
    public void Create_WithATimeToLive_SetsTheNativeTtl_AndTheEnvelopesExpirationTime()
    {
        var command = new ArrangeShipment(Guid.NewGuid(), Guid.NewGuid(), "Ada", "1 Way");
        var sent = new DateTimeOffset(2026, 10, 3, 12, 0, 0, TimeSpan.Zero);

        var message = MassTransitEnvelope.Create(command, "shipping-queue", command.OrderId, command.CommandId, sent, TimeSpan.FromMinutes(10));

        Assert.Equal(TimeSpan.FromMinutes(10), message.TimeToLive);
        using var json = JsonDocument.Parse(message.Body.ToString());
        Assert.Equal(sent.AddMinutes(10), json.RootElement.GetProperty("expirationTime").GetDateTimeOffset());
    }

    [Fact]
    public void Create_WithoutATimeToLive_WritesNoExpiration()
    {
        var command = new ArrangeShipment(Guid.NewGuid(), Guid.NewGuid(), "Ada", "1 Way");

        var message = MassTransitEnvelope.Create(command, "shipping-queue", command.OrderId, command.CommandId, DateTimeOffset.UtcNow);

        using var json = JsonDocument.Parse(message.Body.ToString());
        Assert.False(json.RootElement.TryGetProperty("expirationTime", out _));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"message\":{}}")]
    [InlineData("{\"messageType\":[\"urn:message:X:Y\"]}")]
    public void Read_RejectsAnythingThatIsNotAnEnvelope(string body)
    {
        Assert.Throws<InvalidEnvelopeException>(() => MassTransitEnvelope.Read(BinaryData.FromString(body)));
    }

    [Fact]
    public void MessageAs_RejectsAMessageOfTheWrongShape()
    {
        var envelope = MassTransitEnvelope.Read(BinaryData.FromString(
            "{\"messageType\":[\"urn:message:Integration.EventBus.Commands:ArrangeShipment\"],\"message\":{\"orderId\":\"not-a-guid\"}}"));

        Assert.Throws<InvalidEnvelopeException>(() => envelope.MessageAs<ArrangeShipment>());
    }
}
