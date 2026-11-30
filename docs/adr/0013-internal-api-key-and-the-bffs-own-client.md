---
status: accepted
date: 2026-09-30
---

# 0013. A shared internal API key for the Processing layer, and the Storefront as a client-credentials client

## Context and Problem Statement

Two kinds of caller reach the APIs. The Processing-layer workers and the saga call key-protected, state-changing endpoints (reserve, charge, ship, set an order's status, fetch a payment token). The Storefront, an Experience-layer web app, calls Orders.Api's partner routes for its customers. Neither may be left wide open locally, and Azure would use managed identities and Entra ID. What credential does each use?

## Considered Options

- Leave service-to-service calls open locally.
- One shared key (`X-Internal-Api-Key`) for the Processing layer, validated by a shared scheme; the Storefront would use the same key.
- The shared key for the Processing layer only; the Storefront gets its **own client-credentials client** (`storefront-web`) on Orders.Api's partner flow.

## Decision Outcome

Chosen option: **the internal key for workers and the saga; a first-party client-credentials client for the Storefront.**

- `BuildingBlocks.ServiceAuth`: scheme `InternalApiKey` (both values SHA-256 hashed, compared with `FixedTimeEquals`, never logged), policy `InternalService`, and a `DelegatingHandler` that stamps the header. It sits beside Orders.Api's JwtBearer, which stays the default scheme; `/v1/internal` is its own route group. Swagger advertises the key only on those endpoints.
- The Storefront never holds the internal key: `/v1/internal` must stay worker-only, and the key in a web-facing process would unlock status changes and payment tokens. It holds its token server-side (cached, refreshed before expiry, replaced after a `401`) and has its own client id so it can be revoked and attributed separately from partners. `InternalKeyNeverSentTests` checks no Storefront call carries the key.
- **In Azure**: managed identities replace the key (each worker requests Entra ID tokens for the target API, nothing shared to rotate, every caller attributable), and the Storefront becomes an app registration with an app role on Orders.Api.

### Consequences

- Good, because nothing is open locally, and the two populations of callers are separate credentials with separate blast radii.
- Bad, because the internal key is one shared secret for every worker: not attributable, and rotating it means redeploying all of them. It is local scaffolding, not a production pattern.

## More Information

- [architecture.md](../architecture.md) §8 (`BuildingBlocks.ServiceAuth`), §9 part 1 (Swagger), §15 part 1 ("The Storefront calls Orders.Api with its own client-credentials client") and part 2 (the token provider), §16 part 0.
- Commits `0531445` Milestone 3a, `68881b6` Milestone 3b part 1, `2401e57` and `4fbd719` Milestone 5 parts 1 and 2.
