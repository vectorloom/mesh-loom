using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Storefront.Web.Models;

namespace Storefront.Web.Controllers;

public sealed class HomeController : Controller
{
    /// <summary>The product list (a Vue app over /api/products).</summary>
    public IActionResult Index() => View();

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error() => View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });

    /// <summary>The friendly page for an empty error response on a page (404 and so on).</summary>
    [Route("Home/Status/{code:int}")]
    public IActionResult Status(int code) =>
        View("Error", new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier, StatusCode = code });
}
