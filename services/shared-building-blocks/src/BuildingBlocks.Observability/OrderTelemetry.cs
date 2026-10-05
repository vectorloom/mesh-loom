using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BuildingBlocks.Observability;

/// <summary>
/// Puts an order's id on the current span (<see cref="MeshLoomTelemetry.OrderIdTag"/>) and into
/// the log scope ("OrderId", which Serilog turns into a property on every line written inside
/// it), so an order can be found by id in the trace store and in Seq alike.
/// </summary>
public static class OrderTelemetry
{
    /// <summary>Tags the current span and opens an "OrderId" log scope; dispose it when the
    /// order's work is done.</summary>
    public static IDisposable? BeginOrderScope(this ILogger logger, Guid orderId)
    {
        MeshLoomTelemetry.TagOrder(orderId);
        return logger.BeginScope(new Dictionary<string, object?> { ["OrderId"] = orderId });
    }

    /// <summary>
    /// For minimal-API endpoints whose route carries the OrderId (<paramref name="routeKey"/>,
    /// "{id}" by default): the request span gets order.id and everything logged while the
    /// endpoint runs gets OrderId. Endpoints without that route value are left alone.
    /// </summary>
    public static TBuilder WithOrderTelemetryFromRoute<TBuilder>(this TBuilder builder, string routeKey = "id")
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            if (!context.HttpContext.Request.RouteValues.TryGetValue(routeKey, out var value)
                || !Guid.TryParse(value?.ToString(), out var orderId))
            {
                return await next(context);
            }

            var logger = context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OrderTelemetry));
            using (logger.BeginOrderScope(orderId))
            {
                return await next(context);
            }
        });
}
