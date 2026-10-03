namespace OrderFulfillment.Orchestrator;

/// <summary>Setting names and queue names the functions bind to. Queue names are constants
/// because trigger attributes need them at compile time; infra/servicebus-config/Config.json
/// declares every one of them.</summary>
public static class OrchestratorSettings
{
    /// <summary>The Service Bus connection string, used by every Service Bus trigger (Connection =
    /// this name) and by the command sender. Locally it carries UseDevelopmentEmulator=true.</summary>
    public const string ServiceBusConnection = "ServiceBusConnection";

    /// <summary>Where the workers send their replies (Milestone 4).</summary>
    public const string FulfillmentRepliesQueue = "fulfillment-replies";
}
