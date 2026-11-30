---
status: accepted
date: 2026-11-30
---

# 0016. A YARP gateway as the local stand-in for Azure API Management

## Context and Problem Statement

Orders.Api's partner routes were published directly. In Azure, partners (and the Storefront) would reach them through API Management, which validates tokens, rate-limits per caller and publishes only the operations meant to be public. Locally nothing did any of that, and `/v1/internal/*` was reachable on the same port as the partner API.

## Considered Options

- Keep calling Orders.Api directly; document APIM.
- A YARP reverse proxy that only routes.
- A YARP gateway that also validates the JWT (the analog of APIM's `validate-jwt`), rate-limits by the validated client id, and blocks `/v1/internal` at the edge; the Storefront calls Orders.Api through it; service-to-service calls stay direct.

## Decision Outcome

Chosen option: **the YARP gateway with edge policies** (`services/api-gateway`).

- **Routes** from configuration: `POST /connect/token` (anonymous, limited per client IP, stricter than the API routes), `/v1/orders` (GET, POST) and `GET /v1/orders/{id}` (partner token required); everything else a ProblemDetails `404`.
- **JWT at the edge** with Orders.Api's issuer, audience, signing key and scope rules, from the same settings (no new secret). Missing, invalid, expired or wrong-scope tokens are a `401` and never forwarded. The Authorization header is forwarded unchanged and **Orders.Api validates it again**: defense in depth, and Orders.Api stays safe to reach directly.
- **`/v1/internal/**` is a `404` at the edge**, with or without a token or the real internal key, from a middleware that runs before routing, so a catch-all route added later can't open it. Inbound `X-Internal-Api-Key` is stripped on every route.
- **Rate limits** partitioned by the **validated** `client_id`, with per-client overrides (`storefront-web` far above partners); `429` ProblemDetails with Retry-After. The limiter is in memory per instance: APIM (or a distributed limiter) is what makes it global.
- **Orders.Api keeps its published port** locally, for tests, E2E and Swagger. In Azure only APIM is public and Orders.Api is private.
- The Location of a `201` is relative today; a response transform rewrites an absolute Location on the backend's host, chosen over forwarded headers so Orders.Api needn't trust them.

### Consequences

- Good, because one partner at its limit can't throttle another or the Storefront, internal routes are unreachable from the edge, and bad tokens never reach Orders.Api.
- Good, because the gateway is in the order's one trace, between the Storefront and Orders.Api (proven by the single-trace E2E).
- Bad, because the edge's policies are code here and policy XML in APIM: the mapping is documented, not shared.
- Bad, because timeouts must nest from the outside in (Storefront > gateway > Orders.Api's pricing call), and a gateway `504` is one more failure the Storefront handles.

## More Information

- [architecture.md](../architecture.md) §19 (the gateway: routes, auth, limits, timeouts, Location), §1 (Integration layer).
- Commits `62d3ef9` Milestone 7 part 2: YARP gateway; `93ef4da` Milestone 7 part 3: Storefront via gateway, compose, E2E.
