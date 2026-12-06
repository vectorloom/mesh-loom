using System.Text.Json;
using BuildingBlocks.Observability;
using Integration.EventBus.Events;
using MediatR;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Orders.Api.FeatureFlags;
using Orders.Api.Idempotency;
using Orders.Api.Pricing;
using Orders.Contracts;
using Orders.Domain;
using Orders.Infrastructure;
using Orders.Infrastructure.Idempotency;
using Processing.Rules;

namespace Orders.Api.Orders;

public class CreateOrderCommandHandler(
    OrdersDbContext db,
    Integration.EventBus.IIntegrationEventBus eventBus,
    IFraudCheck fraudCheck,
    IFraudCheckToggle fraudCheckToggle,
    InventoryApiClient inventory,
    IOptions<IdempotencyOptions> idempotencyOptions,
    TimeProvider time,
    ILogger<CreateOrderCommandHandler> logger)
    : IRequestHandler<CreateOrderCommand, CreateOrderResult>
{
    private static readonly EventId OrderFlaggedForReview = new(3001, nameof(OrderFlaggedForReview));
    private static readonly EventId FraudCheckSkipped = new(3012, nameof(FraudCheckSkipped));

    public async Task<CreateOrderResult> Handle(CreateOrderCommand command, CancellationToken cancellationToken)
    {
        var request = command.Request;

        // Milestone 6b: an Idempotency-Key first, so a repeat is answered from the stored response
        // without pricing (or even reaching Inventory.Api) again. Milestone 7: and without
        // evaluating the FraudCheck flag, so a replay returns the first response (PendingReview or
        // Pending) even if the flag changed in between. The key replays an outcome; it doesn't
        // re-decide it.
        string? requestHash = null;
        if (command.IdempotencyKey is { } key)
        {
            var clientId = command.CreatedByClientId
                ?? throw new InvalidOperationException("An Idempotency-Key needs the calling client: keys are per client.");
            requestHash = RequestFingerprint.Of(request);
            if (await FindLiveKeyAsync(clientId, key, cancellationToken) is { } existing)
            {
                return Replay(existing, requestHash);
            }

            // An expired record for this key would collide with the new one; it no longer counts.
            await db.IdempotencyKeys
                .Where(k => k.ClientId == clientId && k.Key == key && k.ExpiresAtUtc <= time.GetUtcNow())
                .ExecuteDeleteAsync(cancellationToken);
        }

        // Milestone 6b: priced from Inventory.Api before anything else, so nothing is written and
        // no outbox row is created for an order that is refused: an unknown product is a 422, a
        // price that isn't the current one a 409 (OrderPricing has the comparison rule), and an
        // unreachable Inventory.Api a 503, after the client's retries. Never priced from the
        // caller's numbers. The fraud rule and the saga see Inventory.Api's prices and total.
        var products = await inventory.GetProductsAsync(request.Items.Select(i => i.ProductId).Distinct().ToList(), cancellationToken);
        var currentPrices = OrderPricing.CurrentPrices(request.Items, products);

        // Checked before this order is added, so it can't count itself. Not serialized: two
        // concurrent first orders from the same customer can both see "no previous order" and
        // both count as first. Acceptable for this rule -- the worst case is an extra manual
        // review, never a skipped one.
        var isFirstOrder = !await db.Orders.AnyAsync(o => o.CustomerId == request.CustomerId, cancellationToken);

        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerId = request.CustomerId,
            CreatedByClientId = command.CreatedByClientId,
            Status = OrderStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            PaymentMethodToken = request.PaymentMethodToken,
            RecipientName = request.Shipping.RecipientName,
            ShippingAddress = request.Shipping.Address,
            Lines = request.Items.Select((item, index) => new OrderLineItem
            {
                Id = Guid.NewGuid(),
                ProductId = item.ProductId,
                Quantity = item.Quantity,
                UnitPrice = currentPrices[index],
            }).ToList(),
        };
        order.TotalAmount = order.Lines.Sum(line => line.Quantity * line.UnitPrice);

        // From here the order has its id: on the request span (order.id) and on every log line.
        using var orderScope = logger.BeginOrderScope(order.Id);

        // Milestone 7: the FraudCheck feature flag, read for this request (never at startup), so
        // changing it takes effect on the next order. A missing flag runs the rule (fails closed;
        // FraudCheckToggle). Off, the order is Pending and OrderPlaced says RequiresReview = false;
        // nothing else changes (review endpoints, the saga's own RequiresReview check, replays).
        var fraudCheckState = await fraudCheckToggle.GetStateAsync(cancellationToken);
        var fraudCheckResult = FraudCheckResult.Pass;
        if (fraudCheckState == FraudCheckFlagState.Disabled)
        {
            logger.LogInformation(
                FraudCheckSkipped,
                "FraudCheckSkipped: the FraudCheck flag is off, so order {OrderId} was not checked for review.",
                order.Id);
        }
        else
        {
            fraudCheckResult = fraudCheck.Evaluate(order.ToFraudCheckInput(isFirstOrder));
        }

        if (fraudCheckResult.RequiresReview)
        {
            // Pending -> PendingReview is an allowed edge, so the order is inserted as
            // PendingReview and doesn't start fulfillment (see RequiresReview on OrderPlaced
            // below) until a reviewer approves it (ReviewOrderCommandHandler, Milestone 4).
            order.TransitionTo(OrderStatus.PendingReview);
            logger.LogWarning(
                OrderFlaggedForReview,
                "OrderFlaggedForReview: order {OrderId} for customer {CustomerId} ({TotalAmount}) held as PendingReview. Reason: {Reason}",
                order.Id,
                order.CustomerId,
                order.TotalAmount,
                fraudCheckResult.Reason);
        }

        db.Orders.Add(order);

        var orderPlaced = new OrderPlaced(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            order.Id,
            order.CustomerId,
            order.TotalAmount,
            order.Lines.Select(line => new OrderPlacedLineItem(line.ProductId, line.Quantity, line.UnitPrice)).ToList(),
            // Not the token (Milestone 4b): it stays in OrdersDb, and Workers.Payment fetches it
            // just in time, so it's in no message, outbox row or saga history.
            PaymentMethodToken: null,
            order.RecipientName,
            order.ShippingAddress,
            RequiresReview: fraudCheckResult.RequiresReview,
            OrderedAtUtc: order.CreatedAt);

        // Enqueues into both outboxes (MassTransit's for Service Bus, EventGridOutboxMessages for
        // Event Grid) without touching the network -- the single SaveChangesAsync below commits
        // the Order row and both outbox rows in one transaction. See docs/coding-standards.md,
        // "Transactional outbox, not a bare dual write". A flagged order routes to no Service Bus
        // queue, so only the Event Grid row is written for it.
        await eventBus.PublishAsync(orderPlaced, cancellationToken);

        var response = OrderMapping.ToResponse(order);
        string? body = null;

        // Milestone 6b: the key, its request's fingerprint and the response go into the same
        // SaveChangesAsync as the order and both outbox rows, so a stored key always has its order
        // and an order placed with a key always has its key. Only a placed order is stored: a 409
        // (price changed), 422 (unknown product), 400 or 503 returned above wrote nothing, so the
        // client can fix the cart and retry with the same key, which then places the order. Storing
        // those would make the key replay the refusal for 24 h, after the customer fixed it.
        if (command.IdempotencyKey is { } idempotencyKey)
        {
            body = JsonSerializer.Serialize(response, JsonSerializerOptions.Web);
            var now = time.GetUtcNow();
            db.IdempotencyKeys.Add(new IdempotencyRecord
            {
                ClientId = command.CreatedByClientId!,
                Key = idempotencyKey,
                RequestHash = requestHash!,
                OrderId = order.Id,
                ResponseStatusCode = StatusCodes.Status201Created,
                ResponseBody = body,
                CreatedAtUtc = now,
                ExpiresAtUtc = now + idempotencyOptions.Value.KeyLifetime,
            });
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (command.IdempotencyKey is not null && IsDuplicateKey(exception))
        {
            // A concurrent request with the same client and key committed first: the primary key
            // picked it as the winner, and this whole transaction (order, both outbox rows, key)
            // rolled back. Answer as its replay.
            db.ChangeTracker.Clear();
            var winner = await FindLiveKeyAsync(command.CreatedByClientId!, command.IdempotencyKey, cancellationToken)
                ?? throw new InvalidOperationException("The idempotency key collided, but its record can't be read back.", exception);
            logger.LogInformation("A concurrent request with the same idempotency key placed order {WinnerOrderId} first; replaying it.", winner.OrderId);
            return Replay(winner, requestHash!);
        }

        BusinessMetrics.OrderPlaced(fraudCheckResult.RequiresReview, FraudCheckToggle.ToTag(fraudCheckState));

        logger.LogInformation(
            "Order {OrderId} placed for customer {CustomerId}: {TotalAmount}, status {Status}, payment method {MaskedPaymentMethodToken}.",
            order.Id,
            order.CustomerId,
            order.TotalAmount,
            order.Status,
            PaymentMethodTokenMasking.Mask(order.PaymentMethodToken));

        return new CreateOrderResult(response, StatusCodes.Status201Created, body, Replayed: false);
    }

    private Task<IdempotencyRecord?> FindLiveKeyAsync(string clientId, string key, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        return db.IdempotencyKeys.AsNoTracking()
            .SingleOrDefaultAsync(k => k.ClientId == clientId && k.Key == key && k.ExpiresAtUtc > now, cancellationToken);
    }

    /// <summary>The stored response, if this is the same request; a different body under the same
    /// key is refused (422), so a reused key can't silently return someone else's order.</summary>
    private CreateOrderResult Replay(IdempotencyRecord record, string requestHash)
    {
        if (!string.Equals(record.RequestHash, requestHash, StringComparison.Ordinal))
        {
            throw new IdempotencyKeyReusedException();
        }

        using var orderScope = logger.BeginOrderScope(record.OrderId);
        logger.LogInformation("Replaying order {OrderId} for a repeated idempotency key.", record.OrderId);
        var order = JsonSerializer.Deserialize<OrderResponse>(record.ResponseBody, JsonSerializerOptions.Web)!;
        return new CreateOrderResult(order, record.ResponseStatusCode, record.ResponseBody, Replayed: true);
    }

    /// <summary>A violation of IdempotencyKeys' primary key (SQL Server 2627; 2601 for a unique
    /// index), not of any other constraint.</summary>
    private static bool IsDuplicateKey(DbUpdateException exception) =>
        exception.InnerException is SqlException { Number: 2627 or 2601 } sql
        && sql.Message.Contains(OrdersDbContext.IdempotencyKeysTable, StringComparison.Ordinal);
}

/// <summary>The client already used this Idempotency-Key for a different request: a 422, with
/// nothing written.</summary>
public sealed class IdempotencyKeyReusedException()
    : Exception("This Idempotency-Key was already used with a different request.");
