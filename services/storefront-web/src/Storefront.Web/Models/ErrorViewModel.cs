namespace Storefront.Web.Models;

public class ErrorViewModel
{
    public string? RequestId { get; set; }

    /// <summary>Set for an empty error response re-executed to the error page (404 and so on).</summary>
    public int? StatusCode { get; set; }

    public bool ShowRequestId => !string.IsNullOrEmpty(RequestId);
}
