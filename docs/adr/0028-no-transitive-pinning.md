---
status: accepted
date: 2026-11-28
---

# 0028. No transitive pinning: a direct reference where a package must be lifted, and check what actually loads

## Context and Problem Statement

Twice a transitive dependency carried an advisory: SSH.NET through Testcontainers, and `System.Security.Cryptography.Pkcs` 9.0.11 through EF Core SqlServer and `Microsoft.Data.SqlClient`. Central Package Management can force a version everywhere with `CentralPackageTransitivePinningEnabled`.

## Considered Options

- `CentralPackageTransitivePinningEnabled`.
- A central version plus a direct `PackageReference` only in the projects that bring the vulnerable package in.

## Decision Outcome

Chosen option: **direct references where needed; no transitive pinning.**

- Transitive pinning was tried and rejected twice. For SSH.NET it mis-resolved unrelated transitive versions (`Asp.Versioning.Abstractions`) inconsistently between restore and publish. For Pkcs it moved resolved versions in 7 of the 13 solutions (IdentityModel 7.7.1 → 8.23.0, `Microsoft.Extensions.*` 10.0.0 → 10.0.12). With direct references the only change in all 13 was the intended package.
- **The Pkcs lesson:** the pin cleared NuGet's audit but changed nothing at runtime. `Microsoft.AspNetCore.App` ships its own `System.Security.Cryptography.Pkcs.dll`, which wins conflict resolution, so the DLL that loads is the shared framework's, from the base image. The real fix was the runtime image (`aspnet:10.0.15`, ADR [0027](0027-pin-every-image-and-cdn-asset.md)), verified inside the rebuilt image. The pin was removed in the 2026-11 maintenance step, once EF Core 10.0.15 brought a fixed Pkcs itself.

### Consequences

- Good, because each override is visible in the project that needs it, with a comment, and nothing else moves.
- Bad, because an override has to be added per consuming project and removed by hand when upstream catches up.
- Bad, because the audit can be green while the process loads the vulnerable copy; for anything in the shared framework, the runtime image is what to check.

## More Information

- [architecture.md](../architecture.md) §16 ("The patched Pkcs never reached the ASP.NET Core hosts"), §17 ("The Pkcs pin is gone"); the SSH.NET comment in `Directory.Packages.props`.
- Commits `ae385fe` Milestone 6 part 5a, `f4f0a88` Milestone 6 part 5b, `c5290ad` Maintenance 2026-11.
