using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Messaging.ServiceBus;

namespace OrderFulfillment.Orchestrator.Messaging;

/// <summary>
/// Reads and writes MassTransit's JSON envelope (content type application/vnd.masstransit+json),
/// the wire format Orders.Api and the workers use on Service Bus, so the orchestrator can talk to
/// them without running a MassTransit bus.
/// <para>
/// Why a helper and not MassTransit's own Azure Functions integration: that integration
/// (MassTransit.WebJobs.ServiceBus) is built for the in-process WebJobs model, not the isolated
/// worker this app runs on, and its current releases are the commercial v9. The envelope itself
/// is small and documented (https://masstransit.io/documentation/configuration/serialization):
/// only the fields MassTransit needs to route a message to a consumer are written here.
/// MassTransitEnvelopeCompatibilityTests pin both directions against a real MassTransit 8 bus on
/// the pinned Service Bus emulator (docs/architecture.md section 2c).
/// </para>
/// </summary>
public static class MassTransitEnvelope
{
    public const string ContentType = "application/vnd.masstransit+json";

    /// <summary>The same options MassTransit's System.Text.Json serializer uses for the inner
    /// message: camelCase on write, case-insensitive on read.</summary>
    public static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    /// <summary>MassTransit's message type URN, e.g.
    /// urn:message:Integration.EventBus.Commands:ChargePayment.</summary>
    public static string MessageTypeOf(Type type) => $"urn:message:{type.Namespace}:{type.Name}";

    public static string MessageTypeOf<T>() => MessageTypeOf(typeof(T));

    /// <summary>
    /// A Service Bus message carrying <paramref name="message"/> in a MassTransit envelope,
    /// addressed to <paramref name="queueName"/>. CorrelationId is set on both the envelope and the
    /// native message; the MessageId is the envelope's, so a deterministic id gives a re-sent
    /// command the same identity.
    /// </summary>
    public static ServiceBusMessage Create<T>(
        T message,
        string queueName,
        Guid correlationId,
        Guid messageId,
        DateTimeOffset sentTime,
        TimeSpan? timeToLive = null)
        where T : notnull
    {
        // The runtime type, not T: a message passed as an interface must still be written (and
        // routed by MassTransit) as its concrete type, with all of its properties.
        var type = message.GetType();
        var envelope = new JsonObject
        {
            ["messageId"] = messageId.ToString(),
            ["correlationId"] = correlationId.ToString(),
            ["conversationId"] = correlationId.ToString(),
            ["sourceAddress"] = "sb://servicebus-emulator/order-fulfillment-orchestrator",
            ["destinationAddress"] = $"sb://servicebus-emulator/{queueName}",
            ["messageType"] = new JsonArray(MessageTypeOf(type)),
            ["message"] = JsonSerializer.SerializeToNode(message, type, SerializerOptions),
            ["sentTime"] = sentTime.UtcDateTime.ToString("O"),
            ["headers"] = new JsonObject(),
        };

        var serviceBusMessage = new ServiceBusMessage(BinaryData.FromString(envelope.ToJsonString()))
        {
            ContentType = ContentType,
            MessageId = messageId.ToString(),
            CorrelationId = correlationId.ToString(),
        };

        if (timeToLive is { } ttl)
        {
            // Both: the native TimeToLive is what Service Bus expires, and the envelope's
            // expirationTime is what MassTransit reads into ConsumeContext.ExpirationTime and
            // carries onto its delayed-redelivery copies (docs/architecture.md section 2a).
            serviceBusMessage.TimeToLive = ttl;
            envelope["expirationTime"] = (sentTime + ttl).UtcDateTime.ToString("O");
            serviceBusMessage.Body = BinaryData.FromString(envelope.ToJsonString());
        }

        return serviceBusMessage;
    }

    /// <summary>Parses an envelope MassTransit (or <see cref="Create{T}"/>) wrote. Throws
    /// <see cref="InvalidEnvelopeException"/> for anything that isn't one.</summary>
    public static ReceivedEnvelope Read(BinaryData body)
    {
        JsonElement root;
        try
        {
            root = JsonDocument.Parse(body.ToMemory()).RootElement;
        }
        catch (JsonException ex)
        {
            throw new InvalidEnvelopeException("The message body is not JSON.", ex);
        }

        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("messageType", out var types) || types.ValueKind != JsonValueKind.Array
            || !root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidEnvelopeException("The message body is not a MassTransit envelope (no messageType array or message object).");
        }

        return new ReceivedEnvelope(
            types.EnumerateArray().Select(t => t.GetString()).OfType<string>().ToList(),
            GuidOrNull(root, "messageId"),
            GuidOrNull(root, "correlationId"),
            message.Clone());
    }

    private static Guid? GuidOrNull(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var id)
            ? id
            : null;
}

/// <param name="MessageTypes">MassTransit lists the concrete type first, then its interfaces.</param>
public sealed record ReceivedEnvelope(
    IReadOnlyList<string> MessageTypes,
    Guid? MessageId,
    Guid? CorrelationId,
    JsonElement Message)
{
    public bool Is<T>() => MessageTypes.Contains(MassTransitEnvelope.MessageTypeOf<T>());

    /// <summary>The inner message as <typeparamref name="T"/>. Throws
    /// <see cref="InvalidEnvelopeException"/> when it doesn't deserialize.</summary>
    public T MessageAs<T>() => (T)MessageAs(typeof(T));

    /// <inheritdoc cref="MessageAs{T}"/>
    public object MessageAs(Type type)
    {
        try
        {
            return Message.Deserialize(type, MassTransitEnvelope.SerializerOptions)
                ?? throw new InvalidEnvelopeException($"The {type.Name} message is null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidEnvelopeException($"The message does not deserialize as {type.Name}.", ex);
        }
    }
}

public sealed class InvalidEnvelopeException(string message, Exception? inner = null) : Exception(message, inner);
