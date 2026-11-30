---
status: accepted
date: 2026-11-29
---

# 0017. Partner reads are scoped to the creating client; another client's order is a 404, not a 403

## Context and Problem Statement

Until Milestone 6b any valid partner token could read any order (ADR [0018](0018-ownership-and-prices-left-to-the-storefront.md)). A partner should see the orders it placed and nothing else. When it asks for one that isn't its own, what does it get?

## Considered Options

- Scope by a client-to-customers mapping (configuration per partner).
- Scope by **the creating client**: record the token's `client_id` on the order, filter reads by it.
- For someone else's order: `403 Forbidden`, or the same `404` a missing order gets.

## Decision Outcome

Chosen option: **scope to the creating client, and answer `404`.**

- `Order.CreatedByClientId`, set from `client_id` on create and never in `OrderResponse`; `GET /v1/orders/{id}` and `GET /v1/orders?customerId=` filter by it. The `PartnerApi` policy also requires a `client_id` claim, so a token that says nothing about its client is a `403`, not a client of its own.
- A `403` would say "this order exists, and it isn't yours". Order ids are Guids, but they travel (logs, support tickets, URLs, partner systems), so a `403`/`404` difference would let any client test whether an id is a real order. Another client's order gets the same status and body as a missing one; the tests compare the two.
- Orders placed before 6b have no client, and guessing in a backfill would give some client the wrong orders, so they match nobody (checked in code: EF Core would turn `== null` into `IS NULL` and match every legacy row).
- A creating-client scope needs no new configuration and is what a partner should see. A customer who orders through two partners has two disjoint histories, on purpose.

### Consequences

- Good, because existence isn't disclosed, and no configuration maps partners to customers.
- Bad, because a Storefront customer's pre-6b orders disappeared from "My orders" locally; a real system with history would backfill from an audit trail it trusts.
- Bad, because the scope is per client, not per customer: every Storefront customer shares `storefront-web`, so the Storefront keeps its own per-customer check.

## More Information

- [architecture.md](../architecture.md) §18 (decision 1), §12 (risk 1 closed, with the tests), §10 (Milestone 6b manual check, step 5).
- Commit `55dd308` Milestone 6b part 1; E2E in `0399a71` Milestone 6b part 4.
