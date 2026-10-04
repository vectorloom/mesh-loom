using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Storefront.Web.Identity;

/// <summary>
/// ASP.NET Core Identity's store for the Storefront's customer accounts, in its own database
/// (StorefrontIdentity, own least-privilege login, on the shared SQL Server container), like
/// every other data-owning service. A customer's CustomerId on orders is their Identity user id.
/// In Azure this would be Entra ID External ID instead (docs/architecture.md section 15).
/// The Storefront keeps nothing else here: the cart lives in the session, orders in Orders.Api.
/// </summary>
public sealed class StorefrontIdentityDbContext(DbContextOptions<StorefrontIdentityDbContext> options)
    : IdentityDbContext<IdentityUser>(options);
