using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.FeatureManagement;
using Orders.Api.FeatureFlags;

namespace Orders.Api.Tests;

/// <summary>
/// FraudCheckToggle on the real Microsoft.FeatureManagement, without a host or containers
/// (Milestone 7): declared true or false is what it says; missing or misnamed fails closed
/// (Missing, which the handler treats as on) and warns once; and the flag is read on every call,
/// so a configuration reload changes the next answer.
/// </summary>
public class FraudCheckToggleTests
{
    [Theory]
    [InlineData("true", FraudCheckFlagState.Enabled)]
    [InlineData("false", FraudCheckFlagState.Disabled)]
    public async Task ADeclaredFlag_IsWhatItSays(string value, FraudCheckFlagState expected)
    {
        using var host = new ToggleHost(new() { ["FeatureManagement:FraudCheck"] = value });

        Assert.Equal(expected, await host.Toggle.GetStateAsync());
        Assert.Empty(host.Logs.Warnings);
    }

    [Theory]
    [InlineData("true", FraudCheckFlagState.Enabled)]
    [InlineData("false", FraudCheckFlagState.Disabled)]
    public async Task TheMicrosoftSchema_AsAzureAppConfigurationProducesIt_IsReadToo(string enabled, FraudCheckFlagState expected)
    {
        using var host = new ToggleHost(new()
        {
            ["feature_management:feature_flags:0:id"] = "FraudCheck",
            ["feature_management:feature_flags:0:enabled"] = enabled,
        });

        Assert.Equal(expected, await host.Toggle.GetStateAsync());
    }

    /// <summary>The library reads each of these exactly like false (verified on 4.8.0); only an
    /// explicit false may turn a fraud control off, so they fail closed.</summary>
    [Theory]
    [InlineData("FeatureManagement:FraudCheck", "flase")]
    [InlineData("FeatureManagement:FraudCheck", "0")]
    [InlineData("FeatureManagement:FraudCheck", "")]
    [InlineData("feature_management:feature_flags:0:enabled", "flase")]
    public async Task AnUnreadableValue_IsMissing_NotOff(string key, string value)
    {
        var settings = new Dictionary<string, string?> { [key] = value };
        if (key.StartsWith("feature_management", StringComparison.Ordinal))
        {
            settings["feature_management:feature_flags:0:id"] = "FraudCheck";
        }

        using var host = new ToggleHost(settings);

        Assert.Equal(FraudCheckFlagState.Missing, await host.Toggle.GetStateAsync());
        Assert.Single(host.Logs.Warnings);
    }

    [Fact]
    public async Task AFlagWithFiltersThatDontMatch_IsADeliberateOff()
    {
        using var host = new ToggleHost(new()
        {
            ["FeatureManagement:FraudCheck:EnabledFor:0:Name"] = "TimeWindow",
            ["FeatureManagement:FraudCheck:EnabledFor:0:Parameters:End"] = "Mon, 01 Jan 2024 00:00:00 GMT",
        });

        Assert.Equal(FraudCheckFlagState.Disabled, await host.Toggle.GetStateAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("FraudChek")]
    [InlineData("fraud-check")]
    public async Task AMissingOrMisnamedFlag_IsMissing_AndWarnsOncePerProcess(string? misnamedKey)
    {
        var settings = new Dictionary<string, string?> { ["FeatureManagement:SomethingElse"] = "true" };
        if (misnamedKey is not null)
        {
            settings[$"FeatureManagement:{misnamedKey}"] = "false";
        }

        using var host = new ToggleHost(settings);

        Assert.Equal(FraudCheckFlagState.Missing, await host.Toggle.GetStateAsync());
        Assert.Equal(FraudCheckFlagState.Missing, await host.Toggle.GetStateAsync());
        Assert.Equal(FraudCheckFlagState.Missing, await host.Toggle.GetStateAsync());
        var warning = Assert.Single(host.Logs.Warnings);
        Assert.StartsWith("FraudCheckFlagMissing:", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoFeatureManagementSectionAtAll_IsMissing()
    {
        using var host = new ToggleHost([]);

        Assert.Equal(FraudCheckFlagState.Missing, await host.Toggle.GetStateAsync());
    }

    [Fact]
    public async Task AConfigurationReload_ChangesTheNextAnswer()
    {
        using var host = new ToggleHost(new() { ["FeatureManagement:FraudCheck"] = "true" });
        Assert.Equal(FraudCheckFlagState.Enabled, await host.Toggle.GetStateAsync());

        host.Set("FeatureManagement:FraudCheck", "false");
        Assert.Equal(FraudCheckFlagState.Disabled, await host.Toggle.GetStateAsync());

        host.Set("FeatureManagement:FraudCheck", "true");
        Assert.Equal(FraudCheckFlagState.Enabled, await host.Toggle.GetStateAsync());
    }

    [Fact]
    public async Task StartupLog_NamesTheState()
    {
        using var host = new ToggleHost(new() { ["FeatureManagement:FraudCheck"] = "false" });

        await host.Toggle.LogStartupStateAsync();

        Assert.Contains(host.Logs.Lines, line => line.StartsWith("FraudCheckFlagState:", StringComparison.Ordinal) && line.Contains("disabled", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(FraudCheckFlagState.Enabled, "enabled")]
    [InlineData(FraudCheckFlagState.Disabled, "disabled")]
    [InlineData(FraudCheckFlagState.Missing, "missing")]
    public void MetricTag_IsTheClosedSet(FraudCheckFlagState state, string tag) =>
        Assert.Equal(tag, FraudCheckToggle.ToTag(state));

    private sealed class ToggleHost : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly IConfigurationRoot _configuration;

        public ToggleHost(Dictionary<string, string?> settings)
        {
            _configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(_configuration);
            services.AddLogging(logging => logging.AddProvider(Logs));
            services.AddFeatureManagement();
            services.AddSingleton<FraudCheckToggle>();
            _services = services.BuildServiceProvider();
            Toggle = _services.GetRequiredService<FraudCheckToggle>();
        }

        public FraudCheckToggle Toggle { get; }

        public ListLoggerProvider Logs { get; } = new();

        public void Set(string key, string value)
        {
            _configuration[key] = value;
            _configuration.Reload();
        }

        public void Dispose() => _services.Dispose();
    }

    private sealed class ListLoggerProvider : ILoggerProvider
    {
        private readonly List<(LogLevel Level, string Line)> _entries = [];

        public IReadOnlyList<string> Lines => Snapshot().Select(e => e.Line).ToList();

        public IReadOnlyList<string> Warnings => Snapshot().Where(e => e.Level == LogLevel.Warning && e.Line.StartsWith("FraudCheck", StringComparison.Ordinal)).Select(e => e.Line).ToList();

        public ILogger CreateLogger(string categoryName) => new ListLogger(this);

        public void Dispose()
        {
        }

        private List<(LogLevel Level, string Line)> Snapshot()
        {
            lock (_entries)
            {
                return [.. _entries];
            }
        }

        private sealed class ListLogger(ListLoggerProvider provider) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (provider._entries)
                {
                    provider._entries.Add((logLevel, formatter(state, exception)));
                }
            }
        }
    }
}
