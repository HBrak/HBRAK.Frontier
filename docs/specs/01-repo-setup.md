# 01 Repository setup

**Purpose.** Create an empty, building solution. **Depends on:** nothing. **Blocks:** everything.

## Hard rules
- **No git actions of any kind** (no branch, add, commit, stash, checkout, rm, push). The user handles git. Edit files as ordinary files only.
- The new projects do not reference, move or change any old project folder that may still be there.

## Steps
1. Create the projects below under `src/` and `tests/`, and a new solution file `HBRAK.Frontier.Automation.sln` in the root that contains only them.
2. Shared build settings must not reach other projects in the repository. Put `Directory.Build.props` and `Directory.Packages.props` in **both** `src/` and `tests/`, never in the root. Both pairs import one file, `build/Common.props` (and `build/Packages.props`).
3. Create root folders `config/`, `config/tiers/` and `behaviours/`, each with a `.gitkeep`.
4. Add the lines `ghost-catalog.json`, `logs/`, `data/`, `config/*.local.yaml` to `.gitignore` if they are missing.

The old projects and the old `HBRAK.Frontier.sln` are approved for deletion and are removed by the lead, not by this unit. Do not delete anything; if some are still there, leave them and build only the new solution.

## Projects (all `net10.0`, nullable and implicit usings on, warnings as errors, invariant globalisation)
| Path | Type | References | Packages |
|---|---|---|---|
| `src/HBRAK.Frontier.Domain` | library | - | - |
| `src/HBRAK.Frontier.Ghost` | library | - | `Microsoft.Extensions.Logging.Abstractions` |
| `src/HBRAK.Frontier.Automation` | library | Domain, Ghost | `YamlDotNet`, `Microsoft.Extensions.Logging.Abstractions` |
| `src/HBRAK.Frontier.App` | exe, assembly name `hbrak-frontier` | all three | `Microsoft.Extensions.Hosting` |
| `tests/HBRAK.Frontier.Testing` | library | Domain, Ghost | `Microsoft.Extensions.TimeProvider.Testing` |
| `tests/HBRAK.Frontier.Tests` | xUnit tests | all above | `xunit`, `xunit.runner.visualstudio`, `Microsoft.NET.Test.Sdk` |

- Central package management, latest stable versions.
- `config/` (with sub-folders) and `behaviours/` are copied to the App output directory.
- `docs/samples/*` is copied to the Tests output under `samples/`.
- `HBRAK.Frontier.App/Program.cs` only prints the version and returns 0.

## Repository conventions (apply to every later spec)
- Namespace = project name + folder. One public type per file, except the contract files of spec 02.
- `System.Text.Json` only. UTF-8 everywhere; numbers parsed and written with the invariant culture.
- Time via injected `TimeProvider`; never `DateTime.Now` or `Task.Delay` without it.
- No static mutable state. Every async method takes a `CancellationToken`.
- Tests never start `ghostprotocol.exe` and never need the game.
- No git actions, here or in any later unit.

## Acceptance criteria
1. `dotnet build HBRAK.Frontier.Automation.sln` succeeds with 0 warnings on a machine with SDK 10.
2. `dotnet test HBRAK.Frontier.Automation.sln` succeeds with one placeholder test that loads `samples/get_vitals.json`.
3. Nothing outside `src/`, `tests/`, `build/`, `config/`, `behaviours/`, `.gitignore` and the new solution file was changed.
4. The root has no `Directory.Build.props` or `Directory.Packages.props`.
5. Domain has no project or package references; Ghost has no reference to Domain; no new project references an old one.
6. The build succeeds whether or not old project folders are present.

## Out of scope
Any product code. CI. Publishing. README changes.
