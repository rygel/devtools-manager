# Implementation roadmap and gap tracker

Last updated: 2026-12-16

This document is the internal record of the December 2026 audit: what was verified, what is
missing against [DESIGN.md](../DESIGN.md), which GitHub tickets track the gaps, and in what
order the work is being implemented.

It intentionally does not duplicate the user-facing support catalogue. The authoritative
runtime-generated view is `devtools support`; the hand-written summaries live in
[README.md](../README.md), [ECOSYSTEMS.md](../ECOSYSTEMS.md), and
[UPDATING.md](UPDATING.md).

## Verified baseline (2026-12-15 audit)

- Full test suite: **555 passed, 0 failed**.
- CLI publish succeeds for `win-x64`, `linux-x64`, and `osx-arm64`.
- Desktop publish succeeds for `linux-x64` and `osx-arm64` (compile/publish only; Linux/macOS
  runtime behaviour is tracked by issue #8).
- A minimal Bazel project reproduces issue #2: an advisory `.bazelversion` pin is reported as a
  missing toolchain and makes `doctor` exit 1.

## How implementation is organized

Work is split into small, non-overlapping batches. Sub-agents work in separate worktrees with
self-contained briefs and do not commit, push, or open PRs. The parent thread:

1. reads each resulting diff,
2. resolves overlaps,
3. runs the full build/test suite,
4. commits and pushes accepted work on feature branches,
5. links the resulting commit/PR back to the GitHub issue.

No batch is considered done from a sub-agent summary alone.

## Ticket map

### Correctness and core scanning

| Issue | Gap | Status |
|---|---|---|
| #2 | Advisory-only launcher requirements reported as missing toolchains | Done in `9dc3f07` |
| #3 | Stable project identity across folder moves | Done in `27a41fd` |
| #4 | Incremental rescans with marker metadata cache | Done in `42df5f7` |
| #5 | Filesystem watching / journal replay | Done in `a0d7158` (foreground watch slice) |
| #6 | Labelled corpus and benchmark gates | Done in `e4f7f6c` |

### Release, CI, and platform validation

| Issue | Gap | Status |
|---|---|---|
| #7 | Integrate stacked branches, CI, license, versioning, current artifacts | Queued; CI workflow can be prepared in parallel once the first batch lands |
| #8 | Linux/macOS runtime, desktop accessibility and large-list performance validation | Queued after #7 |
| #9 | Refresh Avalonia, SQLite and test-stack dependencies to compatible current versions | Done in `e114e21` (Avalonia 12.2.2, Microsoft.Data.Sqlite 11.0.1, Microsoft.NET.Test.Sdk 18.13.0, xunit 2.9.3, xunit.runner.visualstudio 4.0.2) |
| #23 | macOS trash-backed cleanup | Done in `3a42914` |
| #24 | Remove or reintegrate orphan `DevTools.Server` | Done in `def42f9` |

### Support accuracy and documentation

| Issue | Gap | Status |
|---|---|---|
| #10 | Support output and docs must distinguish resolved, inventoried, advisory and detected-only; remove stale JSON-store/tier/network statements | Done in `b432a5c` |

### Management completeness

| Issue | Gap | Status |
|---|---|---|
| #11 | Single-project pin/unpin creation | Done in `68f573f` |
| #12 | Prune unused toolchains through owning managers | Done in `5b5066e` |
| #13 | Opt-in package-cache cleaning | Done in `d528fc2` |
| #14 | Execute undo/rollback where managers support it | Done in `60e50a2` |
| #15 | Sync/import committed `devtools.lock` | Done in `7aada25` |

### Desktop experience

| Issue | Gap | Status |
|---|---|---|
| #16 | Dashboard, activity/audit view, disk treemap/toolchain-cache modes, tags/notes/overrides, multi-select bulk actions, global-default toggle | Dashboard/Activity slice done in `0da0705`; tags/notes/overrides and global-default actions done in `e6f1c9f`; disk treemap/toolchain-cache modes and multi-select bulk actions remain |

### Ecosystem depth

| Issue | Gap | Status |
|---|---|---|
| #17 | Full Gradle version-catalog resolution | Done in `0c7c290` |
| #18 | Expand lockfile vulnerability audit coverage | Done in `7c8d6f0` |
| #19 | Dockerfile and devcontainer drift comparison | Done in `b315bc9` |
| #20 | Erlang inventory and requirements | Done in `7bfdf80` |
| #21 | Winget ownership detection and Python.org update route | Done in `ad8db5b` |
| #22 | Changelog/release-note links for outdated toolchains | Done in `ba9fa47` |
| #25 | Declarative provider plugin extensibility | Done in `0d940ed` (TOML manifests for discovery, install templates and manual pin/activate hints; see [PROVIDERS.md](PROVIDERS.md)) |

## Active implementation batches

### Batch 1

- #2 — advisory resolution semantics.
- #3 — stable identity across moves.
- #10 — support/docs accuracy.
- #24 — remove orphan `DevTools.Server`.

### Batch 2

- #19 — container/devcontainer drift.
- #20 — Erlang inventory/requirements.
- #21 — winget ownership and Python.org update route.
- #22 — outdated changelog links.

### Later batches

Open after the supported batches: #7 release/CI/license/versioning, #8 Linux/macOS runtime and
desktop validation, and the remaining #16 disk treemap/toolchain-cache and multi-select bulk
actions. Shared files (`ProjectScanner`, `Commands.Support`, the SQLite store, and update planners)
are integrated before further work starts.

## Documentation rules going forward

- `devtools support` must be generated from the same catalogues the scanner uses. If a claim
  cannot be generated or verified from code, it does not belong in the support matrix.
- README support tables must distinguish:
  - detected,
  - parsed/declared,
  - inventoried,
  - installable/updatable,
  - advisory-only,
  - detected-only.
- DESIGN.md describes intent and tracks departures in §19; it must not retain superseded
  statements (for example JSON-store wording after the SQLite migration).
- ECOSYSTEMS.md tier tables must be updated in the same change that adds or removes support.
- UPDATING.md must gain a sourced row whenever an update/install route changes.
- Every closed GitHub issue should reference the commit or PR that satisfies its acceptance
  criteria. “Implemented by a sub-agent” is not a completion state.

## Release gate

Do not describe a build as release-ready until all of the following are true:

- stacked branches are integrated and pushed,
- CI passes on Windows, Linux, and macOS,
- a license is present,
- version/changelog/tag process is documented,
- current `win`/`linux`/`macos` artifacts are built from the release commit,
- Linux/macOS runtime smoke tests have actually run on those platforms,
- stale `dist/` binaries from earlier prototypes are removed or regenerated.


