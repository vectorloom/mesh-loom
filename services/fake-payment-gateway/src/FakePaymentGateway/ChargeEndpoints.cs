using BuildingBlocks.ServiceAuth;
using FakePaymentGateway.Contracts;
using FluentValidation;

namespace FakePaymentGateway;

public static class ChargeEndpoints
{
    private const string IdempotencyKeyHeader = "Idempotency-Key";

    public static RouteGroupBuilder MapChargeEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/charges", async (
            ChargeRequest request,
            HttpRequest httpRequest,
            IValidator<ChargeRequest> validator,
            PaymentGatewayService gateway,
            CancellationToken cancellationToken) =>
        {
            if (!TryGetIdempotencyKey(httpRequest, out var idempotencyKey, out var missingKeyProblem))
            {
                return missingKeyProblem;
            }

            var validation = await validator.ValidateAsync(request, cancellationToken);
            if (!validation.IsValid)
            {
                return Results.ValidationProblem(validation.ToDictionary());
            }

            var result = gateway.Charge(idempotencyKey, request);
            return Results.Ok(result);
        })
        .RequireAuthorization(InternalServiceAuthDefaults.PolicyName)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .WithName("CreateCharge")
        .WithSummary("Charge a card. Idempotent via the Idempotency-Key header, like Stripe.")
        .Produces<ChargeResult>();

        group.MapGet("/charges", (Guid? orderId, PaymentGatewayService gateway) =>
            orderId is null || orderId == Guid.Empty
                ? Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["orderId"] = ["The orderId query parameter is required."],
                })
                : Results.Ok(gateway.ChargesForOrder(orderId.Value)))
        .RequireAuthorization(InternalServiceAuthDefaults.PolicyName)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .WithName("ListChargesForOrder")
        .WithSummary("Every charge recorded for an order (GET /v1/charges?orderId=...), so a refund can be keyed by OrderId without re-POSTing the charge. An empty list means it was never charged.")
        .Produces<IReadOnlyList<ChargeResult>>()
        .ProducesValidationProblem();

        group.MapPost("/charges/by-order/{orderId:guid}/refund", (Guid orderId, HttpRequest httpRequest, PaymentGatewayService gateway) =>
            TryGetIdempotencyKey(httpRequest, out var idempotencyKey, out var missingKeyProblem)
                ? Results.Ok(gateway.RefundByOrder(orderId, idempotencyKey))
                : missingKeyProblem)
        .RequireAuthorization(InternalServiceAuthDefaults.PolicyName)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .WithName("RefundOrder")
        .WithSummary("Compensation keyed by OrderId: refunds every approved charge of the order, or records a Voided tombstone if it was never charged, so a later charge for it is refused. Idempotent.")
        .Produces<OrderRefundResult>();

        group.MapPost("/charges/{id:guid}/refund", (
            Guid id,
            RefundRequest? request,
            HttpRequest httpRequest,
            PaymentGatewayService gateway) =>
        {
            if (!TryGetIdempotencyKey(httpRequest, out var idempotencyKey, out var missingKeyProblem))
            {
                return missingKeyProblem;
            }

            var result = gateway.Refund(id, idempotencyKey, request ?? new RefundRequest());
            return result is null
                ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Charge not found.")
                : Results.Ok(result);
        })
        .RequireAuthorization(InternalServiceAuthDefaults.PolicyName)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .WithName("RefundCharge")
        .WithSummary("Refund a charge. Idempotent via the Idempotency-Key header.")
        .Produces<RefundResult>()
        .ProducesProblem(StatusCodes.Status404NotFound);

        return group;
    }

    private static bool TryGetIdempotencyKey(HttpRequest request, out string idempotencyKey, out IResult problem)
    {
        if (request.Headers.TryGetValue(IdempotencyKeyHeader, out var values) && !string.IsNullOrWhiteSpace(values.FirstOrDefault()))
        {
            idempotencyKey = values.First()!;
            problem = Results.Empty;
            return true;
        }

        idempotencyKey = string.Empty;
        problem = Results.Problem(
            statusCode: StatusCodes.Status400BadRequest,
            title: "Missing Idempotency-Key header.",
            detail: $"The '{IdempotencyKeyHeader}' header is required so retried requests are handled idempotently.");
        return false;
    }
}
