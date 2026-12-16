# Declarative provider plugins

Built-in providers are compiled into DevTools. A declarative provider plugin adds one
user-supplied tool provider without compiling code: a small TOML manifest in the plugins
directory tells DevTools where a tool's version directories live, how to read each version,
and optionally which argv templates install, pin or activate it.

A manifest is data only. There are no shell strings, scripts, or code execution paths:
every command is an argv array and DevTools never passes it through a shell.

## Where manifests live

Put `*.toml` files directly in the plugins directory under the application data directory:

| Platform | Default plugins directory |
|---|---|
| Windows | `%APPDATA%\devtools\plugins` |
| macOS | `~/Library/Application Support/devtools/plugins` |
| Linux | `${XDG_DATA_HOME:-~/.local/share}/devtools/plugins` |

`DEVTOOLS_HOME` moves the application data directory, so it also moves the plugins
directory. `DEVTOOLS_PLUGINS` overrides the plugins directory directly (useful for tests
and portable installs).

Only files matching `*.toml` in that directory are read; subdirectories are ignored.
Manifest files are loaded in case-insensitive filename order, then ordinal order.

## Manifest format (`schema = 1`)

The format is flat TOML keys: strings (basic `"..."` or literal `'...'`), integers,
booleans, and single-value-type arrays. Table headers (`[section]`), inline tables, dotted
keys and duplicate keys are rejected. Unknown keys are rejected too, so a typo fails loudly
instead of being ignored.

### Required keys

| Key | Type | Meaning |
|---|---|---|
| `schema` | integer | Must be `1`. |
| `id` | string | Unique plugin id. Starts with a letter or digit; then letters, digits, `.`, `_`, `-`; at most 64 characters. Also the default manager label and display name. |
| `tool` | string | A known `ToolKind` name from `ToolKinds.TryParse` (display label or enum name, case-insensitive), for example `node`, `jdk`, `dotnet`, `rust`, `bazel`. Unknown names are rejected. |
| `roots` | array of strings | Non-empty list of install roots to scan. Each entry must be absolute after `~` and environment-variable expansion (`%NAME%`). Missing/undefined environment variables and relative paths are rejected. Entries may be directory globs (see below). |
| `dirname_pattern` | string (regex) | Exactly one of `dirname_pattern` or `probe` is required. Pattern applied to each version directory's name. |
| `probe` | array of strings | Alternative to `dirname_pattern`. Non-empty argv array run for each candidate version directory. Requires `probe_pattern`; `dirname_pattern`, `probe`, and `probe_pattern` are mutually consistent. |
| `probe_pattern` | string (regex) | Required with `probe`; applied to the probe's combined stdout and stderr. |

### Optional keys

| Key | Type | Meaning |
|---|---|---|
| `display_name` | string | Human-friendly name shown by `devtools support`. Defaults to `id`. Must not be empty. |
| `description` | string | Short description shown by `devtools support`. Must not be empty if present. |
| `manager` | string | Value stored in `Toolchain.Manager` for discoveries. Defaults to `id`. Must not be empty if present. |
| `install` | array of strings | Argv template for installing a missing version. Must be a non-empty array of non-empty strings. |
| `install_requires_network` | boolean | Whether the install step requires network access. Default `true`; only meaningful with `install`. |
| `pin` | array of strings | Argv template for pinning a project to a version. Parsed and validated, but kept as a manual hint in this slice. |
| `activate` | array of strings | Argv template for activating a version. Parsed and validated, but kept as a manual hint in this slice. |
| `update` | array of strings | Argv template that `devtools update` runs for a toolchain this plugin manages. `{version}` is the installed version. |
| `uninstall` | array of strings | Argv template that `devtools prune-toolchains` runs to remove one installed version. |
| `default` | array of strings | Argv template that `devtools default` and the toolchain detail page run to make one installed version the global default. |

### Root globs

Every `roots` entry is a directory path. A segment may contain `*` (any run of characters)
and `?` (one character). There is no recursive `**`. A glob expands to the directories it
matches; each matched directory is a root, and each **immediate subdirectory** of a root is
a candidate version directory. Version directories are never walked recursively.

```toml
roots = ["~/.mytool/versions"]
# Candidate versions: ~/.mytool/versions/<name>/
```

```toml
roots = ["~/.mytool/versions", "C:/Tools/*/mytool/versions"]
# Both the fixed path and every matching C:/Tools/<x>/mytool/versions directory are roots.
```

Glob matching is case-insensitive on Windows and case-sensitive elsewhere. Roots that do
not exist or cannot be read simply produce no toolchains; that is normal for an uninstalled
tool, not a diagnostic.

### Version extraction

Give exactly one version source:

- **Directory name:** `dirname_pattern` is a .NET regular expression applied to the
  directory name. If it contains a named group `(?<version>...)`, that group is the version.
  Otherwise the first participating capture group is used, or the whole match if there are
  no capture groups. The extracted version is trimmed and must be a single token with no
  whitespace or control characters; otherwise that directory is skipped.
- **Probe argv:** `probe` is run for each candidate version directory. `probe_pattern` is
  applied to the probe's `stdout + "\n" + stderr`, using the same group rules as
  `dirname_pattern`. The probe runs with stdin closed, no shell, a hard timeout from the
  provider `ProviderContext.ProbeTimeout`, and the candidate version directory as its
  working directory. Non-zero exits, timeouts and unmatched output skip that directory.
  Probe-based discovery is skipped when scanning with `--no-probe` (`AllowProbing = false`).
  `probe` may not use `{version}` because the version is not known until it returns.

Regular expressions use a 250 ms match timeout; a timeout skips that item instead of
hanging the scan.

### Templates and placeholders

`probe`, `install`, `pin`, `activate`, `update`, `uninstall` and `default` are argv arrays, not shell command lines. Each
element must be a non-empty string with no control characters or newlines. These
metacharacters are rejected inside any single argument: `|`, `;`, `<`, `>`, `&` alone
or `&&`, backtick, and `$(`. A single `&` inside a longer argument (such as a URL query
string) is allowed. Validation messages point at the offending argument.

Placeholders are substituted per argument without shell parsing:

| Placeholder | `probe` | `install`, `pin`, `activate`, `update`, `uninstall`, `default` |
|---|---|---|
| `{tool}` | `ToolKinds.Display(tool)` (e.g. `rust` for `ToolKind.Rustc`) | same |
| `{root}` | Candidate version directory being probed | Concrete prefix of the first `roots` entry, truncated before its first wildcard segment |
| `{version}` | Rejected (version unknown) | Target version being installed/pinned/activated; for `update`, `uninstall` and `default`, the installed version |

Unknown identifier placeholders such as `{foo}` are rejected. Other braces (for example
JSON-looking arguments) are left literal.

For example, with `roots = ["~/.tools/*/mytool/versions"]`, `{root}` in an install
template is the expanded `~/.tools` prefix before the first wildcard segment, while in a
probe template it is each candidate version directory found under a matched root
(`~/.tools/<x>/mytool/versions/<candidate>`).

### Install behavior

`devtools install` consults a plugin's `install` template only when no compiled-in manager
applies to the missing tool (the built-in planner chose `manual`). When a built-in manager
(for example `fnm`, `asdf` or `sdkman`) is chosen, the built-in step wins unchanged.

When the plugin template applies and the requirement asks for a concrete version, the
plan contains a runnable step: `FileName` is the first rendered argv element, `Arguments`
is the rest, `RequiresNetwork` comes from `install_requires_network` (default `true`), and
the description names the plugin id. The step participates in the normal plan fingerprint,
`--apply --yes --plan TOKEN` confirmation, audit entry and timeout handling.

Requirements whose version is not selected automatically (ranges and unknown constraints)
still produce the usual manual "choose a version" step; the plugin template is not used to
guess a version.

`pin` and `activate` are not executed in this slice. When a plugin declares either, the
rendered command appears as a manual hint on the manual install step (or on the plugin
install step's hint). No pin file is written and no environment patch is applied from a
plugin manifest.

### Commands for installed versions

A toolchain a plugin discovers carries the plugin's `manager` name. For those toolchains the
plugin is a version manager like the compiled-in ones (`VersionManagers` in the code): its
`update`, `uninstall` and `default` templates are used by `devtools update`,
`devtools prune-toolchains` and `devtools default`, and its `install` template rendered with
the installed version is the reinstall command recorded for undo. A verb without a template
stays manual. A compiled-in manager with the same name always wins.

### Diagnostics and failure isolation

Each manifest is parsed and validated independently. Any syntax or validation error skips
that file and produces a `plugin-invalid` warning diagnostic carrying the file path, line
number when available, and a message starting `plugin manifest skipped:`. Unreadable files
produce `plugin-unreadable`, and a second manifest reusing an id produces
`plugin-duplicate-id`. Duplicate ids are compared case-insensitively; the first file in
load order wins.

A bad manifest never throws during scanning. Built-in providers always still run, and
valid sibling manifests still load. Diagnostics are carried on `ToolchainInventory.Diagnostics`,
included in the scan snapshot's `diagnostics`, printed by `devtools scan` (non-JSON), and
listed by `devtools support`.

### Deduplication

Plugin discoveries go through the same inventory de-duplication as built-ins, keyed by
`(tool, version, canonical path)`. A plugin that finds the same installation as a built-in
provider yields one toolchain, not two. Built-in providers run first, so their record is
kept when both are healthy.

### `devtools support`

Plugin manifests are user-supplied, not compiled-in inventory. `devtools support --json`
includes:

- `tools[]`: every tool entry gains `"plugin": true` when any loaded manifest names it.
  Its `category` and `inventoried` values still come from the built-in inventory and
  install-manager tables, so a plugin for an advisory tool does not claim built-in
  inventory for it.
- `plugins[]`: loaded manifests with `id`, `tool`, `displayName`, `description`, `manager`,
  `roots`, `installable` (whether an install template is declared) and `manifest` path.
- `pluginDiagnostics[]`: skipped-manifest diagnostics with `severity`, `code`, `message`,
  `file` and `line`.

Text output adds a `plugins` section listing loaded plugin manifests and their tool plus
any skipped-manifest warnings. When no plugins are discoverable, text output is unchanged.

## Examples

### Directory-name plugin with install template

```toml
# plugins/mytool.toml
schema = 1
id = "mytool"
tool = "julia"
display_name = "Julia (MyTool)"
description = "Julia installations managed by MyTool under ~/.mytool/versions"
manager = "mytool"

# Absolute after ~ and %ENV% expansion. Globs are per path segment (* and ?).
roots = ["~/.mytool/versions", "~/alt/*/mytool/versions"]

# Version = named group "version" in this directory-name regex.
dirname_pattern = '^v?(?<version>[0-9]+(?:\.[0-9]+)*)$'

# Runnable install template when no built-in manager applies.
install = ["mytool", "install", "{version}", "--root", "{root}"]
install_requires_network = true

# Manual hints in this slice.
pin = ["mytool", "pin", "{version}"]
activate = ["mytool", "activate", "{version}"]
```

### Probe-based version plugin

```toml
# plugins/custom-bazel.toml
schema = 1
id = "custom-bazel"
tool = "bazel"
display_name = "Bazel (Custom)"
description = "Bazel builds unpacked under ~/.bazel/manual"

# Each immediate subdirectory of ~/.bazel/manual is a candidate version directory.
roots = ["~/.bazel/manual"]

# Run per candidate directory with that directory as working directory, stdin closed,
# no shell and the scan's probe timeout. {root} is the candidate directory.
probe = ["{root}/bin/bazel", "version", "--for", "{tool}"]
probe_pattern = 'Build label: (?<version>[0-9]+(?:\.[0-9]+)+)'

install = ["bazelisk", "install", "{version}"]
```

### Invalid manifest behavior

Given `plugins/broken.toml`:

```toml
schema = 2
id = "broken"
tool = "not-a-tool"
roots = ["relative/path"]
probe = ["sh", "-c", "tool --version | cat"]
```

`devtools scan` still runs every built-in provider and any valid sibling manifest;
`broken.toml` is skipped and a `plugin-invalid` warning identifies the file and line.
`devtools support` lists the same warning under its plugins section, and
`devtools support --json` reports it in `pluginDiagnostics`.

## What this slice does not do

- No shell strings, scripts, WASM or executable plugin code.
- No automatic pin file editing or environment activation from manifests; `pin` and
  `activate` are validated argv templates surfaced only as manual hints.
- No network catalog lookup for available plugin versions; only installed versions are
  discovered.
- No recursive root globbing (`**` is treated as `*` within one segment, not recursion).
