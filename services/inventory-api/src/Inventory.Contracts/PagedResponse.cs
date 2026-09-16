namespace Inventory.Contracts;

/// <summary>Skip/take paging envelope for list endpoints.</summary>
public record PagedResponse<T>(IReadOnlyList<T> Items, int Skip, int Take, int TotalCount);
