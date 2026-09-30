using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Processing.Rules.Tests;

/// <summary>
/// The fraud-check rule in isolation (docs/coding-standards.md: "Unit tests cover ... the
/// business-rule/fraud-check logic in isolation"), resolved through AddFraudChecks so the
/// options binding and default threshold are exercised too.
/// </summary>
public class FirstOrderHighValueRuleTests
{
    [Fact]
    public void FirstOrderAboveThreshold_IsFlaggedWithReason()
    {
        var result = CreateRule().Evaluate(new FraudCheckInput(1000.01m, IsFirstOrder: true));

        Assert.True(result.RequiresReview);
        Assert.Contains("1000.01", result.Reason);
        Assert.Contains("1000.00", result.Reason);
    }

    [Fact]
    public void FirstOrderExactlyAtThreshold_IsNotFlagged()
    {
        var result = CreateRule().Evaluate(new FraudCheckInput(1000m, IsFirstOrder: true));

        Assert.Equal(FraudCheckResult.Pass, result);
    }

    [Fact]
    public void FirstOrderBelowThreshold_IsNotFlagged()
    {
        var result = CreateRule().Evaluate(new FraudCheckInput(999.99m, IsFirstOrder: true));

        Assert.False(result.RequiresReview);
        Assert.Null(result.Reason);
    }

    [Fact]
    public void RepeatCustomerAboveThreshold_IsNotFlagged()
    {
        var result = CreateRule().Evaluate(new FraudCheckInput(50_000m, IsFirstOrder: false));

        Assert.False(result.RequiresReview);
    }

    [Theory]
    [InlineData(250.01, true)]
    [InlineData(250.00, false)]
    public void CustomThreshold_IsHonored(decimal total, bool expectedReview)
    {
        var rule = CreateRule(new Dictionary<string, string?> { ["FraudCheck:HighValueThreshold"] = "250" });

        var result = rule.Evaluate(new FraudCheckInput(total, IsFirstOrder: true));

        Assert.Equal(expectedReview, result.RequiresReview);
    }

    [Fact]
    public void NegativeThreshold_IsRejected()
    {
        var rule = CreateRule(new Dictionary<string, string?> { ["FraudCheck:HighValueThreshold"] = "-1" });

        Assert.ThrowsAny<Microsoft.Extensions.Options.OptionsValidationException>(
            () => rule.Evaluate(new FraudCheckInput(10m, IsFirstOrder: true)));
    }

    private static IFraudCheck CreateRule(Dictionary<string, string?>? settings = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build();
        return new ServiceCollection()
            .AddFraudChecks(configuration)
            .BuildServiceProvider()
            .GetRequiredService<IFraudCheck>();
    }
}
