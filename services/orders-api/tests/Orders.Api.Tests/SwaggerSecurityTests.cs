using System.Text.Json;

namespace Orders.Api.Tests;

/// <summary>
/// Swagger advertises X-Internal-Api-Key only on the InternalService endpoint, and partner
/// routes keep the document-level Bearer requirement.
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class SwaggerSecurityTests(OrdersApiFixture fixture)
{
    [Fact]
    public async Task InternalEndpoint_RequiresOnlyTheInternalKey_PartnerRoutesKeepBearer()
    {
        using var document = JsonDocument.Parse(await fixture.CreateClient().GetStringAsync("/swagger/v1/swagger.json"));
        var root = document.RootElement;

        var schemes = root.GetProperty("components").GetProperty("securitySchemes");
        Assert.Equal("X-Internal-Api-Key", schemes.GetProperty("InternalApiKey").GetProperty("name").GetString());
        Assert.True(schemes.TryGetProperty("Bearer", out _));

        var statusOperation = root.GetProperty("paths").GetProperty("/v1/internal/orders/{id}/status").GetProperty("put");
        var requirement = Assert.Single(statusOperation.GetProperty("security").EnumerateArray());
        Assert.Equal(["InternalApiKey"], requirement.EnumerateObject().Select(p => p.Name));

        var createOperation = root.GetProperty("paths").GetProperty("/v1/orders").GetProperty("post");
        Assert.False(createOperation.TryGetProperty("security", out _));
        var documentRequirement = Assert.Single(root.GetProperty("security").EnumerateArray());
        Assert.Equal(["Bearer"], documentRequirement.EnumerateObject().Select(p => p.Name));
    }
}
