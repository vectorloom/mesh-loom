---
status: accepted
date: 2026-11-29
---

# 0027. Pin every image as tag@sha256 and every CDN asset with SRI, enforced by guard tests and kept current by Renovate

## Context and Problem Statement

Floating references bit this repo three times:

1. `mendhak/http-https-echo:latest` moved its listening port from 80 to 8080, and every analytics push failed silently from then on (found in Milestone 3e).
2. The Service Bus emulator's database ran on `azure-sql-edge:latest`, a retired image with no version tag, while the Testcontainers fixtures ran something else, so compose and tests disagreed (Milestone 3b).
3. Eleven of twelve Dockerfiles built `FROM sdk:10.0` / `aspnet:10.0`, so a rebuild took whatever runtime the tag pointed to: 10.0.12, whose shared-framework `System.Security.Cryptography.Pkcs` was inside two advisories' range (Milestone 6 part 5b).

## Considered Options

- Tags only, with digests recorded in comments (the state until 2026-11).
- `tag@sha256:<digest>` everywhere, guards that require that form, and Renovate keeping tag and digest current.
- For browser assets: a bundler, local copies, or a CDN pinned to exact versions with Subresource Integrity.

## Decision Outcome

Chosen option: **`tag@sha256` everywhere, guarded, with Renovate; CDN assets pinned with SRI.**

- Compose images are `x-images` anchors (`image: *anchor`); Testcontainers uses `TestImages.cs`; every Dockerfile names its SDK (global.json's version) and runtime with a digest. Guards: `ComposeImagesAreAllPinnedTests` (no inline image, no `latest`, tag and full digest), `ComposeImagesMatchTestImagesTests` (compose and tests identical), `DockerfileImagesArePinnedTests` (every FROM exact, every SDK stage equals global.json, one runtime everywhere).
- A tag is mutable (MCR rebuilds `aspnet:10.0.15` for OS fixes), a digest isn't, so a fresh clone pulls exactly what the tests ran against, which matters most where a change can't be undone (a SQL Server CU migrates the local volume one way). The tag stays next to the digest so the reference still says which release it is.
- Renovate: monthly, all patch and digest updates in one PR, minors per package, majors on approval; regex managers for the compose anchors and `TestImages.cs`; **lockstep groups** where the guards or restore require it (an image in both compose and `TestImages.cs`; the .NET SDK, SDK images and runtime images; MassTransit with `Azure.Messaging.ServiceBus`; the Testcontainers packages); a versioning regex for the SQL Server CU and Functions host tags. CI's actions are pinned to commit SHAs.
- Vue and Bootstrap come from jsdelivr at exact versions with `integrity="sha384-…"` and `crossorigin`; the template's `wwwroot/lib` copies are gone. `LayoutPinningTests` fails for an asset off an allowed CDN, not `x.y.z`, or without integrity.

### Consequences

- Good, because nothing changes on rebuild unless a PR changed it, and that PR runs CI.
- Bad, because every update is a PR (a monthly batch), and digests make diffs noisier.
- Bad, because Renovate can't see `image: *anchor`, so the compose file needs a custom regex manager.

## More Information

- [architecture.md](../architecture.md) §2b (the echo sink), §2a and §9 part 1 (azure-sql-edge), §16 part 0 (Seq and the dashboard), part 5b (Dockerfiles), §17 ("Digests: tag@sha256, not comments", Renovate), §15 part 3 (CDN and SRI).
- Commits `68881b6` Milestone 3b part 1, `4bec75c` Milestone 3e part 3, `5524d8a` Milestone 5 part 3, `fcdf8b3` Milestone 6 part 0, `f4f0a88` Milestone 6 part 5b, `c5290ad` Maintenance 2026-11, `d745a4b` Renovate.
