---
status: accepted
date: 2026-11-28
---

# 0024. Public edges accept a caller's traceparent only by configuration

## Context and Problem Statement

The Storefront (and, since Milestone 7, the gateway) is where outside requests enter. Continuing a caller's `traceparent` lets an E2E test know an order's TraceId in advance. On the internet it would let anyone pick trace ids, force the sampled flag and inject baggage.

## Considered Options

- Always accept incoming trace context.
- Never accept it at the edge.
- A switch, `Observability:AcceptIncomingTraceContext` (default `true`), set explicitly for each public edge: on locally, off for an internet-facing deployment. Internal services always accept, since their callers are our own services.

## Decision Outcome

Chosen option: **the switch.** Turning it off takes two replacements, because two components extract context: ASP.NET Core hosting's `DistributedContextPropagator` (in DI) and OpenTelemetry's ASP.NET Core instrumentation, which re-extracts with OpenTelemetry's default propagator (removing either alone keeps the caller's trace; checked by mutation). Both are replaced by propagators that still inject outgoing context but never extract. Compose sets it explicitly to `true` for the Storefront and the gateway. YARP re-injects trace headers from the gateway's own span, so with the switch off the caller's trace never reaches Orders.Api.

### Consequences

- Good, because the E2E can assert on a known TraceId locally, and production can refuse caller-chosen traces with one setting, while everything downstream still continues the edge's trace.
- Bad, because the setting is read while services are registered: a test host must supply it before the builder runs (Gateway.Tests use `UseSetting`; `ConfigureAppConfiguration` is too late).

## More Information

- [architecture.md](../architecture.md) §16 part 5 ("Accepting a client's `traceparent`"), §19 (the gateway honors the same switch).
- Commits `3f10603` Milestone 6 part 5, `62d3ef9` Milestone 7 part 2.
