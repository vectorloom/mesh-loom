using Integration.EventBus.Replies;

namespace OrderFulfillment.Orchestrator;

/// <summary>Setting names and queue names the functions bind to. Queue names are constants
/// because trigger attributes need them at compile time; infra/servicebus-config/Config.json
/// declares every one of them.</summary>
public static class OrchestratorSettings
{
    /// <summary>The Service Bus connection string, used by every Service Bus trigger (Connection =
    /// this name) and by the command sender. Locally it carries UseDevelopmentEmulator=true.</summary>
    public const string ServiceBusConnection = "ServiceBusConnection";

    /// <summary>Where Orders.Api's outbox sends OrderPlaced; the saga's start trigger (Milestone
    /// 4; Workers.Inventory consumed it as a stand-in until then).</summary>
    public const string OrderPlacedTriggerQueue = "order-placed-trigger";

    /// <summary>Where the workers send their replies.</summary>
    public const string FulfillmentRepliesQueue = FulfillmentReplies.QueueName;

    public const string OrdersApiBaseUrlKey = "OrdersApi:BaseUrl";
}
