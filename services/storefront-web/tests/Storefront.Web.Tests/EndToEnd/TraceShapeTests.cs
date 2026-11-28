namespace Storefront.Web.Tests.EndToEnd;

/// <summary>
/// The rule the single-trace E2E waits on and asserts (<see cref="TraceShape"/>), without a stack.
/// The first gate run of Milestone 6 part 5 read the compensated order's trace before the
/// Storefront's HTTP client spans had arrived in Seq: Orders.Api's POST /v1/orders and
/// Inventory.Api's product lookups looked orphaned, and the parents were there seconds later.
/// </summary>
public sealed class TraceShapeTests
{
    private const string TestSpan = "00000000000000aa";

    [Fact]
    public void AServerSpanWhoseClientParentHasNotArrived_IsAnOrphan_AndTheTraceIsNotWhole()
    {
        List<SeqEvent> arrived = [Span("checkout", TestSpan), Span("orders-api", "client-post")];

        Assert.Equal("orders-api", Assert.Single(TraceShape.Orphans(arrived, TestSpan)).SpanId);
        Assert.False(TraceShape.IsWhole(arrived, TestSpan));
    }

    [Fact]
    public void OnceTheParentArrives_TheTraceIsWhole()
    {
        List<SeqEvent> arrived = [Span("checkout", TestSpan), Span("orders-api", "client-post"), Span("client-post", "checkout")];

        Assert.Empty(TraceShape.Orphans(arrived, TestSpan));
        Assert.True(TraceShape.IsWhole(arrived, TestSpan));
    }

    [Fact]
    public void WithoutTheRoot_TheTraceIsNotWhole_EvenIfNothingElseIsOrphaned()
    {
        List<SeqEvent> arrived = [Span("client-post", "checkout")];

        Assert.False(TraceShape.IsWhole(arrived, TestSpan));
    }

    [Fact]
    public void ASpanWithNoParent_IsAnOrphan_AndLogLinesAreIgnored()
    {
        List<SeqEvent> arrived = [Span("checkout", TestSpan), Span("stray", null), Log("a log line without a span parent")];

        Assert.Equal("stray", Assert.Single(TraceShape.Orphans(arrived, TestSpan)).SpanId);
    }

    private static SeqEvent Span(string id, string? parent) =>
        new("Some.Service", id, "trace", id, parent, "Server", IsSpan: true, new Dictionary<string, string>(), id);

    private static SeqEvent Log(string message) =>
        new("Some.Service", message, "trace", null, null, null, IsSpan: false, new Dictionary<string, string>(), message);
}
