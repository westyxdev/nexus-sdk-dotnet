# Nexus .NET SDK

This is one of the Westyx Nexus SDKs - eight backend SDKs (Go, .NET, Node.js, Python, Spring Boot, Kotlin, PHP, Rust) and three browser SDKs (Angular, React, Vue) sharing one wire contract against the Nexus API. Two invariants apply everywhere: `is_public` was removed from the sync contract (2026-05-25) - a public (`wxp_`) key receives all configs and flags with no per-item visibility filter, and a secret operation is refused by key type/service kind instead; and every release is **tag-driven** - a pushed `vX.Y.Z` git tag on a commit reachable from `origin/main` triggers the publish pipeline, a `main` commit alone releases nothing. This file covers only this repository's own identity, build, test and release commands.

## Identity
- Packages: `WestyxNexus` and five siblings (`.Extensions.Configuration`, `.Extensions.DependencyInjection`, `.FeatureManagement`, `.OpenFeature`, `.Wif.Aws`), all on NuGet
- Targets `net10.0` (LTS)

## Build / test
- Build: `dotnet build WestyxNexus.slnx`
- Test: `dotnet test WestyxNexus.slnx` - the whole solution, because a single project misses the other five
- The suite runs on **Microsoft.Testing.Platform** (xunit.v3 hosts it; `global.json` selects it for `dotnet test`), so there is no VSTest adapter and no `--logger`/`--collect`. Reports come from switches: `--report-trx`, `--coverage --coverage-output-format xml`.
- The platform extensions must stay on the **v1** line (TrxReport 1.x, CodeCoverage 17.x) to match the platform xunit.v3 resolves; the v2 line fails at startup with a `TypeLoadException`.

## Release
Tag-driven. Push a semver tag `vX.Y.Z` on a commit reachable from `origin/main`; CI runs `dotnet pack` and pushes the package to NuGet. The package version comes from the tag (`CI_COMMIT_TAG`); committing to `main` does not release. No tag = no release.

## Docs to update on release
- `CHANGELOG.md`, and the "Latest release" line of this repo's README
- The `public-documentation` repository's `sdks/dotnet` directory, sibling to this repo - `version-history.mdx`, the latest release on `index.mdx`, the pinned version in `installation.mdx`, and any page whose behaviour changed
- The wiki (`dotnet.wiki`) is generated from those pages, never edited by hand: `python3 scripts/wiki_from_docs.py dotnet <wiki checkout>` in `public-documentation`
