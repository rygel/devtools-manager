# Glossary

Domain terms from DESIGN.md §2 (Root, Project, Marker, Ecosystem, Tool, Toolchain, Requirement,
Constraint, Resolution, Provider, Action) keep the meanings given there. This file adds the terms
the code uses for carrying out actions.

**Action Plan**: the list of steps one mutation would take, built from the saved index. The dry
run prints it; `--apply` builds it again and runs it only if nothing changed. Code:
`DevTools.Store.ActionPlan`.

**Step**: one unit of an Action Plan: run a command, edit a file, move a path to the trash,
restore a backup, remove a created file, restore a trashed path, or only record an outcome.
Each step is audited on its own. Code: `ActionStep` and its subtypes.

**Plan token**: a short hash of everything an Action Plan would do. The user reviews a dry run,
then passes its token with `--plan`; a different token means the plan changed and the run is
refused. Code: `DevTools.Providers.PlanToken`.

**Plan id**: the id written on every audit entry of one run, and the id `devtools undo` takes.
It is new for every run and is not the plan token.

**Action executor**: the module that runs an Action Plan under the index lock, checks
confirmation and the plan token, audits each step before and after it runs, and stops when the
audit log cannot be written. Code: `DevTools.Store.ActionExecutor`.

**Guard**: a check on one step, run just before the step. When it returns a reason, the step is
recorded as refused and does not run (for example, a cleanup target that changed since the plan).

**Ports**: the outside effects an action can have, passed in so tests can replace them: the
process runner (`IProcessRunner`) and the trash (`ITrash`). Code: `ActionPorts`.

**Trash**: the platform's recoverable deletion: the Recycle Bin on Windows, `~/.Trash` on macOS,
`gio trash` on Linux. Code: `ITrash`, `PlatformTrash`.

**Audit record**: one entry in the append-only audit log (DESIGN.md §10.3 rule 6). A step writes a
`started` entry before it runs and a final entry after. The final entry carries the typed facts
undo needs: the outcome, the backup path of an edit, and the reverse commands of a toolchain
change. Code: `AuditEntry`.

**Reverse command**: the manager command that takes back one install, update or toolchain prune,
as an argv array, or a manual instruction when the manager cannot run it unattended. It is
recorded when the step runs, by the same provider code that built the forward command, so undo
never parses the text fields. Code: `ManagerCommand`.

**Version manager**: a Provider (DESIGN.md §2) that installs and switches versions of tools, such as
fnm, sdkman, rustup or a plugin manifest with command templates. One entry holds all of its
commands: install, update, uninstall, reinstall and set default. Code: `VersionManager`,
`VersionManagers`.

**Installable**: a tool one of whose preferred managers documents an install command for it. The
CLI's `devtools support` and the desktop Supported page both use this one definition.

**Reviewed command**: a CLI command that changes the machine only after review: a dry run shows
the plan and its token, and `--apply --yes --plan TOKEN` runs that plan if it has not changed. Code:
`Commands.Reviewed` in `DevTools.Cli`.

**CLI contract**: the JSON records the CLI writes and other programs read, with the serializer
both sides use. The desktop app reads a WSL distribution through it. Code: `CliJson`, `CliApplied`,
`CliCleanupPlan`, `CliMigrationPlan`.

**Current project**: an active Project that the latest scan saw. Only current projects are planned
for edits or cleanup; a stale one is reported until a rescan sees it again. Code:
`ProjectRecord.IsCurrent`.

**Index scan**: one scan-and-save of the index under its lock, with the run's options merged into the
stored configuration. Code: `DevTools.Store.IndexScan`.
