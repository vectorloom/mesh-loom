namespace Orders.Contracts;

/// <summary>Optional body of POST /v1/internal/orders/{id}/approve and /reject: why the reviewer
/// decided as they did, for the log.</summary>
public record ReviewDecisionRequest(string? Reason = null);
