---
status: superseded by [0017](0017-another-clients-order-is-404.md) and [0019](0019-server-side-pricing.md)
date: 2026-10-04
---

# 0018. Order ownership and prices left to the Storefront to enforce (Milestone 5)

## Context and Problem Statement

Milestone 5 added the Storefront as a second client of Orders.Api's partner routes. Orders.Api checked only that a token had the `partner.orders` scope: any token could read any order, and `POST /v1/orders` used each line's `UnitPrice` as sent. Milestone 5's scope was the Storefront.

## Considered Options

- Fix both on Orders.Api in Milestone 5.
- Enforce both in the Storefront for its own customers, and record the Orders.Api side as open risks.

## Decision Outcome

Chosen option: **enforce in the Storefront, record the gaps.** The Storefront answered `404` unless an order's `CustomerId` was the signed-in user's, and re-read every price from Inventory.Api at checkout, never trusting the browser. Section 12 listed "any partner token can read any order" and "Orders.Api trusts the caller's `UnitPrice`" as open, together with "`POST /v1/orders` has no idempotency key" (the Storefront set `RetryUnsafeMethods = false` to compensate).

### Consequences

- Good, because Storefront customers were protected from each other and from forged prices.
- Bad, because any other partner client could read every order and set its own prices.

**Superseded** in Milestone 6b: ownership by ADR [0017](0017-another-clients-order-is-404.md), prices by ADR [0019](0019-server-side-pricing.md), and the missing idempotency key by ADR [0020](0020-per-client-idempotency-key.md). The Storefront's per-customer check stays.

## More Information

- [architecture.md](../architecture.md) §15 part 1 ("Ownership and prices are the Storefront's to enforce"), §12 (the three risks, now closed), §18 ("The findings, checked before starting").
- Commits `2401e57` Milestone 5 part 1, `4fbd719` Milestone 5 part 2.
