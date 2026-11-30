---
status: accepted
date: 2026-11-30
---

# 0021. The fraud-check rule behind a feature flag, read per request, failing closed

## Context and Problem Statement

Operations wants to switch the fraud-check rule ("a first-time customer's order over 1000 goes to `PendingReview`") off and on without a deployment, as Azure App Configuration allows. Microsoft.FeatureManagement treats a flag with no definition as **disabled**. For a fraud control that would mean deleting or misspelling one configuration key silently stops reviewing high-value orders.

## Considered Options

- A plain configuration boolean read at startup.
- `Microsoft.FeatureManagement` with the library's semantics (missing = off).
- `Microsoft.FeatureManagement`, evaluated **per request**, wrapped so that only an explicit off turns the rule off.

## Decision Outcome

Chosen option: **a per-request flag that fails closed.**

- One flag, `FeatureManagement:FraudCheck`, on in `appsettings.json`; compose can override it (`FeatureManagement__FraudCheck`). `FraudCheckToggle` reads it through `IFeatureDefinitionProvider` and `IVariantFeatureManager` on every order, never at startup, so a configuration reload or an App Configuration refresh applies to the next order (a test flips it on the running host).
- **Missing counts as on.** So does a value the library can't read: on 4.8.0, `"flase"`, `"0"` and an empty string give exactly the same definition as `false`, evaluated off, so an off result with nothing explicit behind it (a literal `false`, `enabled: false` in the Microsoft schema App Configuration produces, or filters that don't match) is treated as missing. A missing flag logs `FraudCheckFlagMissing` once per process.
- Off: the order is `Pending`, `OrderPlaced` says `RequiresReview = false`, and `FraudCheckSkipped` is logged with the OrderId. Nothing else changes: the review endpoints, the saga's defensive `RequiresReview` check, and Idempotency-Key replays (a replay returns the first response even if the flag changed since). `orders.placed` gains `fraud_check=enabled|disabled|missing`.
- **In Azure**: Azure App Configuration's provider supplies the flag (with a sentinel key to trigger refresh), the app authenticates with its managed identity, and secrets stay in Key Vault, referenced from App Configuration.

### Consequences

- Good, because the risky direction (turning a control off) needs an explicit, visible act, and every order's metric says which state it ran under.
- Bad, because the toggle departs from the library's documented default, which anyone reading the code must know (the class comment and this record say so).
- Bad, because locally an environment variable only changes when the container is recreated; per-request evaluation matters for App Configuration, not for compose.

## More Information

- [architecture.md](../architecture.md) §19 (the flag, its Azure mapping, why fail closed), §9 part 2 (the rule).
- Commit `e8feef0` Milestone 7 part 1: fraud-check feature flag.
