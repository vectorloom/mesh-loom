# Storefront click-through

The headless-browser run recorded in `docs/architecture.md` section 10 ("Milestone 5 end-to-end check: the Storefront in a browser"), kept so it can be repeated. It drives headless Microsoft Edge over the DevTools protocol through the Storefront's real pages: register, browse, add to cart, check out (ends `Completed`), the same customer over 5000 (`Compensated`), a new customer's first order over 1000 (`PendingReview`), and the checkout field errors. It is not part of `build-all.sh`; `StorefrontEndToEndTests` automates the same flows over HTTP.

Run it with the compose stack up, from this folder (a .NET 10 file-based app, no project file):

```bash
dotnet run BrowserFlows.cs
```

It logs each step and writes screenshots to `out/` (gitignored). `MESHLOOM_EDGE_PATH` overrides the Edge executable (default: the standard Windows install path), and `MESHLOOM_STOREFRONT_URL` / `MESHLOOM_INVENTORY_URL` the published ports (default `http://localhost:5112` and `http://localhost:5101`).
