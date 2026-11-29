using BuildingBlocks.Observability;
using FluentValidation;
using Orders.Contracts;
using Storefront.Web.Api;
using Storefront.Web.Cart;
using Storefront.Web.Downstream;
using Storefront.Web.Errors;

namespace Storefront.Web.Checkout;

/// <summary>Server-side validation of the checkout form, before anything is sent downstream. The
/// limits match Orders.Api's CreateOrderCommandValidator.</summary>
public sealed class CheckoutRequestValidator : AbstractValidator<CheckoutRequest>
{
    public CheckoutRequestValidator()
    {
        RuleFor(r => r.PaymentMethodToken)
            .Must(TestPaymentTokens.IsAllowed)
            .WithMessage("Choose one of the test payment methods.");

        RuleFor(r => r.Shipping).NotNull().WithMessage("Enter where to ship the order.");
        RuleFor(r => r.Shipping!.RecipientName)
            .Must(name => !string.IsNullOrWhiteSpace(name)).WithMessage("Enter the recipient's name.")
            .MaximumLength(200).WithMessage("The name can be at most 200 characters.")
            .When(r => r.Shipping is not null)
            .OverridePropertyName("shipping.recipientName");
        RuleFor(r => r.Shipping!.Address)
            .Must(address => !string.IsNullOrWhiteSpace(address)).WithMessage("Enter the shipping address.")
            .MaximumLength(500).WithMessage("The address can be at most 500 characters.")
            .When(r => r.Shipping is not null)
            .OverridePropertyName("shipping.address");
    }
}

/// <summary>
/// Places the signed-in customer's order from their session cart. The order is built only from
/// server-side facts: every price is re-read from Inventory.Api now (never taken from the browser
/// or the cart; since Milestone 6b Orders.Api checks it too, and refuses a stale one),
/// the CustomerId is the Identity user id, and the payment method is one of the allow-listed test
/// tokens. The token appears masked in every log line. The cart is cleared once Orders.Api has
/// accepted the order.
/// <para>
/// Since Milestone 6b Orders.Api checks every price against Inventory.Api itself and refuses the
/// order (409) if one changed between the Storefront's read and its own. The customer then gets a
/// "prices changed" banner with the new prices and is asked to review the cart; the cart is kept.
/// Every attempt sends its Idempotency-Key (<see cref="CheckoutAttempt"/>), so double clicks and
/// retries place one order.
/// </para>
/// </summary>
public sealed class CheckoutService(
    SessionCart cart,
    CartService cartService,
    OrdersApiClient orders,
    CheckoutAttempt attempt,
    IValidator<CheckoutRequest> validator,
    ILogger<CheckoutService> logger)
{
    public async Task<CheckoutResult> PlaceOrderAsync(string customerId, CheckoutRequest request, CancellationToken cancellationToken)
    {
        var validation = await validator.ValidateAsync(request, cancellationToken);
        if (!validation.IsValid)
        {
            throw BffProblemException.Validation(validation.Errors
                .GroupBy(e => ToCamelCase(e.PropertyName))
                .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).Distinct().ToArray()));
        }

        var lines = await cart.GetAsync(cancellationToken);
        if (lines.Count == 0)
        {
            throw BffProblemException.Unprocessable("Your cart is empty.");
        }

        var products = await cartService.LookUpAsync(lines, cancellationToken);
        if (products.Values.Any(p => p is null))
        {
            throw BffProblemException.Unprocessable("Some items in your cart are no longer available. Remove them and try again.");
        }

        var orderRequest = new CreateOrderRequest(
            customerId,
            lines.Select(line => new CreateOrderLineItemRequest(line.ProductId, line.Quantity, products[line.ProductId]!.Price)).ToList(),
            request.PaymentMethodToken!,
            new ShippingDetails(request.Shipping!.RecipientName!.Trim(), request.Shipping.Address!.Trim()));

        var idempotencyKey = await attempt.KeyAsync(cancellationToken);
        OrderResponse order;
        try
        {
            order = await orders.CreateOrderAsync(orderRequest, idempotencyKey, cancellationToken);
        }
        catch (DownstreamApiException refused) when (refused.ProblemType == OrderProblemTypes.IdempotencyKeyReused)
        {
            // This attempt's key already placed an order for a different cart or address: an
            // earlier try that went through although the customer never saw its answer, then a
            // change. Don't place another blindly; a new key makes a deliberate retry possible.
            logger.LogWarning("Orders.Api refused customer {CustomerId}'s checkout: its idempotency key was already used for a different order.", customerId);
            await attempt.FinishAsync(cancellationToken);
            throw BffProblemException.Unprocessable(
                "It looks like an earlier attempt already placed an order. Please check My orders before placing this one again.");
        }
        catch (DownstreamApiException refused) when (refused.PriceChanges.Count > 0)
        {
            logger.LogInformation("Orders.Api refused customer {CustomerId}'s order: {Count} price(s) changed.", customerId, refused.PriceChanges.Count);
            throw BffProblemException.PriceChanged(refused.PriceChanges
                .Select(change => new PriceChangeView(
                    change.ProductId,
                    products.TryGetValue(change.ProductId, out var product) && product is not null ? product.Name : "An item in your cart",
                    change.SubmittedPrice,
                    change.CurrentPrice))
                .ToList());
        }

        MeshLoomTelemetry.TagOrder(order.OrderId);
        await cart.ClearAsync(cancellationToken);
        await attempt.FinishAsync(cancellationToken);

        logger.LogInformation(
            "Placed order {OrderId} for customer {CustomerId}: {LineCount} line(s), total {TotalAmount}, status {Status}, payment method {PaymentMethod}.",
            order.OrderId,
            customerId,
            orderRequest.Items.Count,
            order.TotalAmount,
            order.Status,
            TestPaymentTokens.Mask(request.PaymentMethodToken));

        return new CheckoutResult(order.OrderId, order.Status);
    }

    private static string ToCamelCase(string path) =>
        string.Join('.', path.Split('.').Select(part => part.Length == 0 ? part : char.ToLowerInvariant(part[0]) + part[1..]));
}
