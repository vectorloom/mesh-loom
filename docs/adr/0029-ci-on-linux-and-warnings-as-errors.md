---
status: accepted
date: 2026-11-30
---

# 0029. CI on Linux runs build-all.sh on every push and PR; warnings are errors, except NuGet audit

## Context and Problem Statement

Until 2026-11 the suite ran only on the author's Windows machine, and nothing stopped warnings from piling up (two had, by Milestone 7). A newly published NuGet advisory, on the other hand, appears without any change in the repo.

## Considered Options

- No CI; local gate runs only.
- CI on Windows, matching development.
- CI on a pinned Linux runner running the same `./build-all.sh` (unit and Testcontainers tests; E2E stays local, it needs the compose stack and its secrets).
- Warnings: allowed; errors everywhere; errors except the NuGet vulnerability audit (NU1901-NU1904).

## Decision Outcome

Chosen option: **Linux CI running `build-all.sh`; `TreatWarningsAsErrors` repo-wide, tests included, with NU1901-NU1904 left as warnings.**

- `.github/workflows/build.yml` on `ubuntu-24.04` (named, not `-latest`), actions pinned to commit SHAs, `contents: read`, no secrets, a 90-minute timeout; `TestResults/` uploaded on failure. A Linux pre-flight in the pinned SDK container found three portability bugs before the first push: `build-all.sh` not executable in git, the Event Grid emulator pushing to `host.docker.internal` (Docker Desktop only; mapped to `host-gateway`), and two fixtures calling the emulator at `localhost` instead of the container's `Hostname`.
- The root `Directory.Build.props` sets `TreatWarningsAsErrors` for all 51 projects (49 when it was added, plus the gateway's two). NU1901-NU1904 stay warnings: an advisory published today against a package already in use must not turn unrelated PRs red; Renovate handles advisories, and the warning still prints. `WarningsAsErrorsGuardTests` fails if the root stops setting it, exempts anything else, or a project or nested props opts out. The two existing warnings were fixed (no pragma); the only suppressions are the pre-existing, commented `AV0021` in five API projects and EF Core's generated migration pragmas.

### Consequences

- Good, because every change is built and tested on a second OS, and a new warning fails where it is introduced.
- Bad, because the E2E suites are still local-only: the CI result doesn't include them.
- Bad, because a compiler or analyzer upgrade that adds warnings now breaks the build until fixed.

## More Information

- [architecture.md](../architecture.md) §17 ("CI: build and test on every push and pull request", "Linux"), §19 (warnings as errors).
- Commits `388e915` Add CI, `1d5253f` Milestone 7 part 0: warnings as errors.
