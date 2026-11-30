---
status: accepted
date: 2026-09-30
---

# 0015. Secrets only in infra/.env and user-secrets, with no defaults, and the committed ones replaced

## Context and Problem Statement

The early milestones committed local credentials: SQL login passwords, a compose `sa` fallback, and later the partner token signing key and a client secret (`local-dev-secret-1`) in `appsettings.json`. They only guarded local containers, but the repository is public and a sample teaches by example.

## Considered Options

- Keep local-only defaults in configuration for convenience.
- No secret in any committed file: compose reads them from a gitignored `infra/.env` (template `infra/.env.example`), `dotnet run` from user-secrets; no fallback defaults; services fail fast naming the fix. Replace the committed values rather than rewrite history.

## Decision Outcome

Chosen option: **`infra/.env` and user-secrets, no defaults, fail fast.**

- Compose uses `${VAR:?...}` for every required secret, so it refuses to start without one: the SQL passwords (passed to `sql-init` as sqlcmd variables), `INTERNAL_API_KEY`, `ORDERS_PARTNER_SIGNING_KEY`, the client secrets, `SEQ_ADMIN_PASSWORD`.
- Each service checks its own after `Build()` and throws a message naming the `dotnet user-secrets set` command (Orders.Api requires a signing key of at least 32 bytes; the gateway reuses Orders.Api's key, no new secret).
- The old values stay in public git history; they were changed, not scrubbed, and are no longer accepted. An existing SQL volume had to be recreated.
- No test outside E2E reads `infra/.env` or user-secrets: fixtures generate their own keys per run. E2E reads `infra/.env` (`E2ESecrets`).

### Consequences

- Good, because a fresh clone can't run on a known secret, and CI needs no secrets at all.
- Bad, because the first run takes a setup step (fill in `infra/.env`), and changing a SQL password means recreating the volume.

## More Information

- [architecture.md](../architecture.md) §9 part 1 ("No committed database credentials"), §15 part 1 ("No committed partner-auth secrets"), §17 ("The E2E suites run locally only"); [coding-standards.md](../coding-standards.md), "Security hardening".
- Commits `68881b6` Milestone 3b part 1, `2401e57` Milestone 5 part 1.
