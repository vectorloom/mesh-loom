using BuildingBlocks.Observability;
using Microsoft.FeatureManagement;

namespace Orders.Api.FeatureFlags;

/// <summary>The FraudCheck flag's state for one request.</summary>
public enum FraudCheckFlagState
{
    /// <summary>Declared and on: the first-order high-value rule runs.</summary>
    Enabled,

    /// <summary>Explicitly off: the rule is skipped.</summary>
    Disabled,

    /// <summary>Not declared (deleted or misnamed), or declared with a value that can't be read as
    /// true or false (for example <c>"flase"</c>): treated as <see cref="Enabled"/>.</summary>
    Missing,
}

/// <summary>Whether CreateOrderCommandHandler runs the fraud-check rule (Milestone 7).</summary>
public interface IFraudCheckToggle
{
    /// <summary>The flag's state now. Evaluated on every call, never cached, so a configuration
    /// change (appsettings reload, compose override, Azure App Configuration refresh) applies to
    /// the next order without a restart.</summary>
    Task<FraudCheckFlagState> GetStateAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// The FraudCheck feature flag, failing closed. Microsoft.FeatureManagement treats a flag with no
/// definition as disabled, which for a fraud control would mean that deleting or misspelling one
/// configuration key silently stops reviewing high-value first orders. So a missing definition
/// counts as ENABLED here, and the only way to turn the rule off is to say so explicitly:
/// <list type="bullet">
/// <item><c>"FeatureManagement": { "FraudCheck": false }</c> (the .NET schema: appsettings.json, and
/// compose's FeatureManagement__FraudCheck);</item>
/// <item><c>"enabled": false</c> in the Microsoft schema (what the Azure App Configuration provider
/// produces), which the library reports as status Disabled;</item>
/// <item>or feature filters that don't match this request (a deliberately conditional flag).</item>
/// </list>
/// The library can't tell <c>false</c> from a value it can't read: on 4.8.0, <c>"flase"</c>,
/// <c>"0"</c> and an empty string each give the same filterless definition, evaluated off. So an off
/// result with none of the above behind it counts as Missing too, and so does a definition the
/// library throws on. A Missing flag logs FraudCheckFlagMissing (a warning) once per process, so the
/// misconfiguration is visible without a warning on every order. docs/architecture.md section 19.
/// </summary>
public sealed class FraudCheckToggle(
    IFeatureDefinitionProvider definitions,
    IVariantFeatureManager features,
    IConfiguration configuration,
    ILogger<FraudCheckToggle> logger) : IFraudCheckToggle
{
    public const string FlagName = "FraudCheck";

    private static readonly EventId FlagMissing = new(3010, "FraudCheckFlagMissing");
    private static readonly EventId FlagState = new(3011, "FraudCheckFlagState");

    private int _missingLogged;

    public async Task<FraudCheckFlagState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        // The definition provider re-reads configuration when it changes (it caches only until the
        // configuration's reload token fires), so this is per request too.
        FeatureDefinition? definition;
        bool enabled;
        try
        {
            definition = await definitions.GetFeatureDefinitionAsync(FlagName);
            enabled = definition is not null && await features.IsEnabledAsync(FlagName, cancellationToken);
        }
        catch (FeatureManagementException)
        {
            // A definition the library can't read (e.g. "enabled": "flase" in the Microsoft schema).
            return Missing();
        }

        if (definition is null)
        {
            return Missing();
        }

        if (enabled)
        {
            return FraudCheckFlagState.Enabled;
        }

        return IsExplicitlyOff(definition) ? FraudCheckFlagState.Disabled : Missing();
    }

    /// <summary>Logs the flag's state once at startup (a missing flag also logs its warning here).</summary>
    public async Task LogStartupStateAsync(CancellationToken cancellationToken = default)
    {
        var state = await GetStateAsync(cancellationToken);
        logger.LogInformation(
            FlagState,
            "FraudCheckFlagState: the fraud-check rule is {FraudCheckState} at startup (flag {FeatureFlag}; evaluated again on every order).",
            ToTag(state),
            FlagName);
    }

    /// <summary>The orders.placed fraud_check tag value for a state.</summary>
    public static string ToTag(FraudCheckFlagState state) => state switch
    {
        FraudCheckFlagState.Enabled => BusinessMetrics.FraudCheckEnabled,
        FraudCheckFlagState.Disabled => BusinessMetrics.FraudCheckDisabled,
        _ => BusinessMetrics.FraudCheckMissing,
    };

    private bool IsExplicitlyOff(FeatureDefinition definition) =>
        definition.Status == FeatureStatus.Disabled
        || definition.EnabledFor?.Any() == true
        || string.Equals(configuration[$"FeatureManagement:{FlagName}"], "false", StringComparison.OrdinalIgnoreCase);

    private FraudCheckFlagState Missing()
    {
        if (Interlocked.Exchange(ref _missingLogged, 1) == 0)
        {
            logger.LogWarning(
                FlagMissing,
                "FraudCheckFlagMissing: the feature flag {FeatureFlag} is not defined, or its value can't be read as true or false (FeatureManagement:{FeatureFlag} missing, misnamed or malformed). The fraud-check rule stays ON; declare the flag false to turn it off. Logged once per process.",
                FlagName,
                FlagName);
        }

        return FraudCheckFlagState.Missing;
    }
}
