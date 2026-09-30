using FluentValidation;
using Orders.Api.Orders;
using Orders.Contracts;

namespace Orders.Api.Tests;

/// <summary>
/// Pure FluentValidation rule checks -- no containers, no DI, per docs/coding-standards.md's
/// preference for fast unit tests wherever a scenario doesn't actually need external
/// dependencies. Kept in Orders.Api.Tests (not Orders.Domain.Tests) since CreateOrderCommand and
/// its validator live in Orders.Api, not Orders.Domain -- see CreateOrderCommandValidator.cs for
/// why the validator is registered for the command but reads through to the Contracts DTO.
/// </summary>
public class CreateOrderCommandValidatorTests
{
    private readonly CreateOrderCommandValidator _validator = new();

    [Fact]
    public void ValidRequest_PassesValidation()
    {
        var command = new CreateOrderCommand(new CreateOrderRequest(
            "customer-1",
            [new CreateOrderLineItemRequest(Guid.NewGuid(), 2, 19.99m)],
            TestOrderData.PaymentMethodToken,
            TestOrderData.Shipping));

        var result = _validator.Validate(command);

        Assert.True(result.IsValid);
    }

    [Fact]
    public void EmptyCustomerId_FailsValidation()
    {
        var command = new CreateOrderCommand(new CreateOrderRequest(
            string.Empty,
            [new CreateOrderLineItemRequest(Guid.NewGuid(), 1, 10m)],
            TestOrderData.PaymentMethodToken,
            TestOrderData.Shipping));

        var result = _validator.Validate(command);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName.Contains("CustomerId"));
    }

    [Fact]
    public void EmptyItemList_FailsValidation()
    {
        var command = new CreateOrderCommand(new CreateOrderRequest("customer-1", [], TestOrderData.PaymentMethodToken, TestOrderData.Shipping));

        var result = _validator.Validate(command);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName.Contains("Items"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveQuantity_FailsValidation(int quantity)
    {
        var command = new CreateOrderCommand(new CreateOrderRequest(
            "customer-1",
            [new CreateOrderLineItemRequest(Guid.NewGuid(), quantity, 10m)],
            TestOrderData.PaymentMethodToken,
            TestOrderData.Shipping));

        var result = _validator.Validate(command);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName.Contains("Quantity"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5.5)]
    public void NonPositiveUnitPrice_FailsValidation(decimal unitPrice)
    {
        var command = new CreateOrderCommand(new CreateOrderRequest(
            "customer-1",
            [new CreateOrderLineItemRequest(Guid.NewGuid(), 1, unitPrice)],
            TestOrderData.PaymentMethodToken,
            TestOrderData.Shipping));

        var result = _validator.Validate(command);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName.Contains("UnitPrice"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void MissingPaymentMethodToken_FailsValidation(string? token)
    {
        var result = _validator.Validate(CommandWith(token!));

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName.Contains("PaymentMethodToken"));
    }

    [Fact]
    public void PaymentMethodTokenAt64Chars_Passes_And65Chars_Fails()
    {
        Assert.True(_validator.Validate(CommandWith(new string('t', 64))).IsValid);

        var result = _validator.Validate(CommandWith(new string('t', 65)));
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName.Contains("PaymentMethodToken"));
    }

    [Fact]
    public void MissingShipping_FailsValidation()
    {
        var result = _validator.Validate(CommandWith((ShippingDetails?)null));

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName.Contains("Shipping"));
    }

    [Theory]
    [InlineData("", "1 Analytical Engine Way", "RecipientName")]
    [InlineData("Ada Lovelace", "", "Address")]
    public void EmptyShippingField_FailsValidation(string recipientName, string address, string expectedProperty)
    {
        var result = _validator.Validate(CommandWith(new ShippingDetails(recipientName, address)));

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName.Contains(expectedProperty));
    }

    [Fact]
    public void OverlongShippingFields_FailValidation()
    {
        var result = _validator.Validate(CommandWith(new ShippingDetails(
            new string('n', CreateOrderCommandValidator.RecipientNameMaxLength + 1),
            new string('a', CreateOrderCommandValidator.ShippingAddressMaxLength + 1))));

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName.Contains("RecipientName"));
        Assert.Contains(result.Errors, e => e.PropertyName.Contains("Address"));
    }

    private static CreateOrderCommand CommandWith(string paymentMethodToken) =>
        Command(paymentMethodToken, TestOrderData.Shipping);

    private static CreateOrderCommand CommandWith(ShippingDetails? shipping) =>
        Command(TestOrderData.PaymentMethodToken, shipping);

    private static CreateOrderCommand Command(string paymentMethodToken, ShippingDetails? shipping) =>
        new(new CreateOrderRequest(
            "customer-1",
            [new CreateOrderLineItemRequest(Guid.NewGuid(), 1, 10m)],
            paymentMethodToken,
            shipping!));
}
