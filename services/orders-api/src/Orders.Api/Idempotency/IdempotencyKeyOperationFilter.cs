using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Orders.Api.Idempotency;

/// <summary>
/// Milestone 6b: documents the optional Idempotency-Key header on POST /v1/orders (ApiExplorer
/// already lists it, from the endpoint's [FromHeader] parameter) and the Idempotent-Replayed
/// response header.
/// </summary>
public sealed class IdempotencyKeyOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (operation.OperationId != "CreateOrder")
        {
            return;
        }

        var parameter = operation.Parameters.FirstOrDefault(p => p.In == ParameterLocation.Header && p.Name == IdempotencyOptions.HeaderName);
        if (parameter is null)
        {
            parameter = new OpenApiParameter { Name = IdempotencyOptions.HeaderName, In = ParameterLocation.Header };
            operation.Parameters.Add(parameter);
        }

        parameter.Required = false;
        parameter.Description =
            $"Optional. {IdempotencyOptions.Rule} Keys are per client and remembered for 24 hours (Idempotency:KeyLifetime). " +
            "Sending the same key and body again replays the first response (same status, body and Location, plus Idempotent-Replayed: true) " +
            "instead of placing a second order; the same key with a different body is a 422. A refused order (400, 409, 422, 503) is not " +
            "stored, so the key can be retried once the request is fixed.";
        parameter.Schema = new OpenApiSchema { Type = "string", MinLength = 1, MaxLength = 64, Pattern = IdempotencyOptions.AllowedPattern };

        if (operation.Responses.TryGetValue("201", out var created))
        {
            created.Headers[IdempotencyOptions.ReplayedHeaderName] = new OpenApiHeader
            {
                Description = "\"true\" when this response replays an earlier one for the same Idempotency-Key.",
                Schema = new OpenApiSchema { Type = "string", Enum = [new OpenApiString("true")] },
            };
        }
    }
}
