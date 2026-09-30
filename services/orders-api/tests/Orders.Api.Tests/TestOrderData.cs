using Orders.Contracts;

namespace Orders.Api.Tests;

/// <summary>Valid values for CreateOrderRequest's Milestone 3a payment/shipping fields, for tests
/// that aren't about those fields themselves.</summary>
public static class TestOrderData
{
    public const string PaymentMethodToken = "pm_test_visa_4242";

    public static readonly ShippingDetails Shipping = new("Ada Lovelace", "1 Analytical Engine Way, London");
}
