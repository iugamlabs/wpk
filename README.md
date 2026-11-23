[English](README.md) | [简体中文](README.zh-CN.md)

# WPK — Windows Package Kit

A lightweight Windows CLI to find, locate, and upgrade installed apps and global tools. WPK brings together installation records from Scoop, WinGet, the Windows registry, npm, uv, and the .NET CLI.

## Features

- Search installed apps by name or ID and view their details.
- Find installation folders or open them in File Explorer.
- Preview and delegate upgrades to Scoop, WinGet, npm, `uv tool`, or `dotnet tool`.
- Export inventory as JSON and diagnose unavailable sources.

## Requirements

- Windows x64. The framework-dependent download requires the .NET 10 Runtime.
- Package managers are optional. Global tool inventory uses the npm, uv, and .NET SDK available in the current environment.
- CLI help and human-readable output are currently in Chinese.

## Installation

### Scoop

```powershell
scoop bucket add iugamlabs https://github.com/iugamlabs/scoop
scoop install wpk
wpk --version
```

Scoop installs the Windows x64 Native AOT build. Run `scoop update wpk` to upgrade it.

### Manual download

Download a **win-x64** build from [GitHub Releases](https://github.com/iugamlabs/wpk/releases):

| Asset | Mode | Notes |
| --- | --- | --- |
| `wpk-{version}-win-x64.exe` | Framework-dependent | Needs [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0); IL trim not available for FD |
| `wpk-{version}-win-x64-sc.exe` | Self-contained + trimmed | Bundles the runtime; usually the simplest single-file install |
| `wpk-{version}-win-x64-r2r.exe` | Self-contained + trimmed + ReadyToRun | Faster startup; larger than `-sc` |
| `wpk-{version}-win-x64-aot.zip` | Native AOT | Includes the WinGet DLL and WinMD. Extract all three files into the same folder. No .NET runtime required. |

For `.exe` assets, rename to `wpk.exe` and place on your `PATH`. To enable WinGet inventory, copy `Microsoft.Management.Deployment.winmd` from the matching AOT ZIP next to the executable. Verify the installation with `wpk --version`. Checksums are in `SHA256SUMS.txt`.

## Usage

| Command | Description |
| --- | --- |
| `wpk <name>` | Show app details or matching candidates |
| `wpk find <name>` | Search installed apps |
| `wpk ls` | List installed apps by owner. Use `--all` or `-a` to include unknown owners. |
| `wpk where <name>` | Print the installation folder |
| `wpk open <name>` | Open the installation folder in File Explorer |
| `wpk up <name>` | Upgrade with the appropriate manager; aliases: `update`, `upgrade` |
| `wpk doctor` | Check the environment and inventory sources |

```powershell
wpk find git
wpk where 7zip --exact
wpk up typora --dry-run
wpk up ruff --via uv --dry-run
wpk ls --all --json
wpk --help
```

Use `--exact` to match a full name or ID, `--scope user|machine` to filter by installation scope, and `--verbose` for IDs and diagnostics. See the [usage reference](docs/reference.md) for all options.

## Before upgrading

- WPK searches **installed apps**, not remote package catalogs. Installation, uninstallation, and bulk upgrades are not supported.
- **WinGet recognition does not prove that WinGet installed an app.** WPK keeps recognition and confirmed ownership separate. Unknown ownership stays unknown.
- Use `--dry-run` to preview the target and command without upgrading. WPK may ask you to select an installation or confirm the manager; ambiguous or conflicting targets are refused.
- Apps with no installation record may be missing from the inventory, and some installation folders may be unknown. Run `wpk doctor` to investigate source issues.

## Documentation

Detailed documentation is currently in Chinese:

- [Usage reference](docs/reference.md) — options, matching, upgrade rules, JSON, exit codes, and limitations.
- [Design](docs/design.md) — sources, ownership, deduplication, and architecture.
- [Development](docs/development.md) — build, test, publish, and verification.
