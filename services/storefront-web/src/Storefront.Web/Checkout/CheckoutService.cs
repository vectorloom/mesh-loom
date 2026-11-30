using BuildingBlocks.Observability;
using FluentValidation;
using Microsoft.Extensions.Options;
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
/// The signed-in customer's checkout. Since Milestone 6b part 5 the customer is charged exactly the
/// prices the checkout page showed: <see cref="OpenAsync"/>, which the page calls when it loads,
/// prices the cart from Inventory.Api once and keeps that as the attempt's
/// <see cref="CheckoutSnapshot"/>, and <see cref="PlaceOrderAsync"/> sends the snapshot's prices
/// and key without reading Inventory.Api again. No price ever comes from the browser or the cart.
/// Orders.Api compares every price with its own read at submit, so a snapshot that went stale while
/// the customer sat on the page is a 409: the customer sees the "prices changed" banner, the
/// attempt ends, and the page shows the new prices under a new snapshot and key. A cart that no
/// longer matches the snapshot (changed in another tab) never reaches Orders.Api. The CustomerId
/// is the Identity user id, the payment method one of the allow-listed test tokens, masked in
/// every log line. The cart is cleared once Orders.Api has accepted the order.
/// </summary>
public sealed class CheckoutService(
    SessionCart cart,
    CartService cartService,
    OrdersApiClient orders,
    CheckoutAttempt attempt,
    IValidator<CheckoutRequest> validator,
    IOptions<CartOptions> cartOptions,
    ILogger<CheckoutService> logger)
{
    /// <summary>
    /// What the checkout page shows: the current attempt's snapshot while the cart still matches
    /// it (a reload keeps its prices and key, so it can't place a second order), otherwise the cart
    /// priced now, saved as a new snapshot with a new key. With an unavailable product there is no
    /// snapshot, and the page asks the customer to remove it first.
    /// </summary>
    public async Task<CartView> OpenAsync(CancellationToken cancellationToken)
    {
        var lines = await cart.GetAsync(cancellationToken);
        var snapshot = await attempt.CurrentAsync(cancellationToken);
        if (lines.Count > 0 && snapshot is not null && snapshot.Matches(lines))
        {
            return View(snapshot, []);
        }

        var products = lines.Count == 0 ? new Dictionary<Guid, Inventory.Contracts.ProductResponse?>() : await cartService.LookUpAsync(lines, cancellationToken);
        var unavailable = lines.Where(l => products[l.ProductId] is null).Select(l => l.ProductId).ToList();
        if (lines.Count == 0 || unavailable.Count > 0)
        {
            if (snapshot is not null)
            {
                await attempt.EndAsync(cancellationToken);
            }

            var available = lines.Where(l => products[l.ProductId] is not null)
                .Select(l => new SnapshotLine(l.ProductId, products[l.ProductId]!.Name, l.Quantity, products[l.ProductId]!.Price))
                .ToList();
            return View(new CheckoutSnapshot(string.Empty, available), unavailable);
        }

        var fresh = new CheckoutSnapshot(
            Guid.NewGuid().ToString(),
            lines.Select(l => new SnapshotLine(l.ProductId, products[l.ProductId]!.Name, l.Quantity, products[l.ProductId]!.Price)).ToList());
        await attempt.SaveAsync(fresh, cancellationToken);
        return View(fresh, []);
    }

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

        // No snapshot (the page wasn't loaded, or it showed an unavailable item) or one that no
        // longer matches the cart: the customer hasn't seen prices for what would be ordered.
        var snapshot = await attempt.CurrentAsync(cancellationToken);
        if (snapshot is null || !snapshot.Matches(lines))
        {
            logger.LogInformation("Customer {CustomerId}'s cart doesn't match the checkout page they submitted; asking them to review it.", customerId);
            await attempt.EndAsync(cancellationToken);
            throw BffProblemException.CartChanged();
        }

        var orderRequest = new CreateOrderRequest(
            customerId,
            snapshot.Lines.Select(line => new CreateOrderLineItemRequest(line.ProductId, line.Quantity, line.UnitPrice)).ToList(),
            request.PaymentMethodToken!,
            new ShippingDetails(request.Shipping!.RecipientName!.Trim(), request.Shipping.Address!.Trim()));

        OrderResponse order;
        try
        {
            order = await orders.CreateOrderAsync(orderRequest, snapshot.IdempotencyKey, cancellationToken);
        }
        catch (DownstreamApiException refused) when (refused.ProblemType == OrderProblemTypes.IdempotencyKeyReused)
        {
            // The key already placed an order for a different request. With the body built from
            // the snapshot that can't happen for an unchanged attempt (only the shipping form could
            // differ); treat it like a changed cart: a fresh look, a new key.
            logger.LogWarning("Orders.Api refused customer {CustomerId}'s checkout: its idempotency key was already used for a different order.", customerId);
            await attempt.EndAsync(cancellationToken);
            throw BffProblemException.CartChanged();
        }
        catch (DownstreamApiException refused) when (refused.PriceChanges.Count > 0)
        {
            // The snapshot went stale while the customer was on the page. Ending the attempt makes
            // the next page load show the new prices under a new snapshot and key.
            logger.LogInformation("Orders.Api refused customer {CustomerId}'s order: {Count} price(s) changed since the checkout page loaded.", customerId, refused.PriceChanges.Count);
            await attempt.EndAsync(cancellationToken);
            var names = snapshot.Lines.GroupBy(l => l.ProductId).ToDictionary(g => g.Key, g => g.First().Name);
            throw BffProblemException.PriceChanged(refused.PriceChanges
                .Select(change => new PriceChangeView(
                    change.ProductId,
                    names.TryGetValue(change.ProductId, out var name) ? name : "An item in your cart",
                    change.SubmittedPrice,
                    change.CurrentPrice))
                .ToList());
        }

        MeshLoomTelemetry.TagOrder(order.OrderId);
        await cart.ClearAsync(cancellationToken);
        await attempt.EndAsync(cancellationToken);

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

    private CartView View(CheckoutSnapshot snapshot, IReadOnlyList<Guid> unavailable)
    {
        var views = snapshot.Lines.Select(l => new CartLineView(l.ProductId, l.Name, l.UnitPrice, l.Quantity, l.UnitPrice * l.Quantity)).ToList();
        return new CartView(views, unavailable, views.Sum(v => v.Quantity), views.Sum(v => v.LineTotal), cartOptions.Value.MaxQuantityPerLine);
    }

    private static string ToCamelCase(string path) =>
        string.Join('.', path.Split('.').Select(part => part.Length == 0 ? part : char.ToLowerInvariant(part[0]) + part[1..]));
}
