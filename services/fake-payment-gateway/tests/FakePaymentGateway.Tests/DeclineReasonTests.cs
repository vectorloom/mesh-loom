using System.Globalization;
using FakePaymentGateway.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FakePaymentGateway.Tests;

/// <summary>
/// The decline reason ends up in Orders.Api's status history and logs, so it must read the same
/// whatever the process culture: before Milestone 3e it used the "C0" format, which rendered as
/// "¤5,000" in the containers' invariant culture.
/// </summary>
public class DeclineReasonTests
{
    [Theory]
    [InlineData("")] // invariant, as in the containers
    [InlineData("en-US")]
    [InlineData("de-DE")] // decimal comma, euro symbol
    public void OverLimitDecline_StatesBothAmountsInvariantlyWithTheCurrencyCode(string cultureName)
    {
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
        try
        {
            var gateway = new PaymentGatewayService(
                NullLogger<PaymentGatewayService>.Instance,
                Options.Create(new PaymentGatewayOptions { RandomDeclinesEnabled = false }));

            var result = gateway.Charge(Guid.NewGuid().ToString(), new ChargeRequest(Guid.NewGuid(), 5084m, "pm_test_4242"));

            Assert.Equal(ChargeStatus.Declined, result.Status);
            Assert.Equal("Amount 5084.00 USD exceeds the gateway's 5000.00 USD limit.", result.DeclineReason);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Theory]
    [InlineData(0, "0.00 USD")]
    [InlineData(42.5, "42.50 USD")]
    [InlineData(1234567.891, "1234567.89 USD")]
    public void FormatAmount_IsInvariantWithTwoDecimalsAndNoGroupSeparators(decimal amount, string expected)
    {
        Assert.Equal(expected, PaymentGatewayService.FormatAmount(amount));
    }
}
