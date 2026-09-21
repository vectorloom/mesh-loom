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
            [new CreateOrderLineItemRequest(Guid.NewGuid(), 2, 19.99m)]));

        var result = _validator.Validate(command);

        Assert.True(result.IsValid);
    }

    [Fact]
    public void EmptyCustomerId_FailsValidation()
    {
        var command = new CreateOrderCommand(new CreateOrderRequest(
            string.Empty,
            [new CreateOrderLineItemRequest(Guid.NewGuid(), 1, 10m)]));

        var result = _validator.Validate(command);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName.Contains("CustomerId"));
    }

    [Fact]
    public void EmptyItemList_FailsValidation()
    {
        var command = new CreateOrderCommand(new CreateOrderRequest("customer-1", []));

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
            [new CreateOrderLineItemRequest(Guid.NewGuid(), quantity, 10m)]));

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
            [new CreateOrderLineItemRequest(Guid.NewGuid(), 1, unitPrice)]));

        var result = _validator.Validate(command);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName.Contains("UnitPrice"));
    }
}
