---
status: accepted
date: 2026-10-04
---

# 0014. ASP.NET Core Identity for Storefront customers locally; Entra External ID in Azure

## Context and Problem Statement

Storefront customers sign in to check out and see their orders, and the customer id on an order must be the signed-in user's. Locally there is no identity provider and no mail provider. In Azure, customer identity is a managed service.

## Considered Options

- ASP.NET Core Identity with cookie authentication, in a database of the Storefront's own.
- A local OpenID Connect provider container.
- Entra External ID from the start (needs a tenant; doesn't run offline).

## Decision Outcome

Chosen option: **ASP.NET Core Identity locally, Entra External ID in Azure.**

- `StorefrontIdentity` database on the shared SQL Server container, its own least-privilege login (`storefront_svc`), migrations at startup in Development. Minimal pages: register (signed in at once; no email confirmation, as there is no mail provider), sign in (lockout after 5 failures, local return URLs only), sign out.
- **CustomerId is the Identity user id.** Browsing and the cart are anonymous; checkout and order pages require sign-in, and `/api` answers `401`/`403` instead of redirecting.
- Cookies are HttpOnly and SameSite=Lax; antiforgery is a global filter.
- In Azure: Entra External ID (sign-up and sign-in flows, MFA) with OpenID Connect in the Storefront, and no password store of our own.

### Consequences

- Good, because the whole flow runs offline in compose and in `WebApplicationFactory` tests (Identity on EF Core's in-memory provider).
- Bad, because the sample stores password hashes, which a real deployment would not, and the local and Azure sign-in code paths differ.

## More Information

- [architecture.md](../architecture.md) §15 part 2 ("Identity", "Antiforgery"), §1 (Security row).
- Commit `4fbd719` Milestone 5 part 2.
