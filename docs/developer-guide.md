# Developer Guide: Working on this Solution

This document explains how the solution fits together — which projects do what, how they're wired into each other at build time, and what actually happens end-to-end when a packager builds a suite and it runs on a target device. Read this before making changes that cross project boundaries.

## The big picture

There are really **two applications** in this repo, plus the glue between them:

1. **The Creator** (`SuiteCreatorAvalonia` + `SuiteCreatorAvalonia.Desktop`) — the Avalonia desktop app packagers use to design a suite. It runs on the packager's machine.
2. **The runtime** — everything that ends up inside a built suite and runs on the *target* device: `SuiteSfxStub`, `SuiteExecutor`, `SuiteUserPopup`, and `SuiteProgressPopup`.

The Creator doesn't reference the runtime projects as normal project references. Instead it bundles their **published executables** as content, and stitches them into a single self-extracting suite exe at build time.

```mermaid
flowchart TD
    subgraph Packager["Packager's machine — Suite Creator app"]
        UI["SuiteCreatorAvalonia<br/>(editor UI)"] -->|Build pressed| SB["SuiteBuilder"]
        SB -->|"serialises config"| CFG["SuiteConfig.scfg (JSON)"]
        SB -->|"copies from app's SuiteExec folder"| RT["SuiteExecutor.exe + Popup exes"]
        SB -->|"copies"| PKGS["Installers, files, scripts, logos, popconfig.json"]
        CFG --> ZIP["SuiteFiles.zip"]
        RT --> ZIP
        PKGS --> ZIP
        ZIP -->|"appended to SuiteSfxStub.exe<br/>+ length + 'SUFX' magic trailer"| EXE["Single suite .exe<br/>+ detection rule"]
    end

    EXE -->|"deployed via Intune / SCCM / etc."| STUB

    subgraph Target["Target device — suite runs"]
        STUB["SuiteSfxStub.exe<br/>(reads its own tail)"] -->|"extracts zip"| CACHE["%windir%\\SuiteInstallerCache\\{suiteGUID}<br/>(hardened, admin-only)"]
        STUB -->|"installs/updates newest"| PF["%ProgramFiles%\\SuiteExecutor\\<br/>SuiteExecutor.exe + popup exes"]
        STUB -->|launches| EXEC["SuiteExecutor"]
        EXEC -->|"popup conditions met?"| POP["SuiteUserPopup.exe<br/>(run as logged-in user)"]
        POP -->|"exit code: continue / defer / skip"| EXEC
        EXEC --> RUN["Run stages: closures, packages,<br/>files, registry, env, scripts..."]
        EXEC -.->|"if enabled"| PROG["SuiteProgressPopup.exe"]
        RUN --> DET["Write detection registry key<br/>+ uninstall media"]
    end
```

## Project map

| Project | Role | Notes |
|---|---|---|
| `SuiteCreatorAvalonia` | The editor UI (views, viewmodels, `SuiteBuilder`, settings) | Avalonia 12, MVVM via CommunityToolkit |
| `SuiteCreatorAvalonia.Desktop` | Thin desktop entry point for the Creator | Also owns the MSBuild targets that bundle the runtime exes (see below) |
| `SuiteExecutor` | Runs the suite on the target device: stages, packages, events, popups, detection, fail-safe, deferral | **AOT-published.** Partial `Suite` class split across `Suite.*.cs` files by concern |
| `SuiteUserPopup` | The end-user warning/deferral popup shown before the suite runs | **AOT-published** Avalonia app. Communicates its result back via exit codes |
| `SuiteProgressPopup` | The install-progress window end users see | **AOT-published** Avalonia app |
| `SuiteSfxStub` | Self-extracting bootstrapper the payload zip is appended to | **AOT-published.** Becomes the actual built suite exe |
| `SuiteCreatorModels` | Shared models & enums, including `SuiteExecConfig` (the `.scfg` schema) | Referenced by both Creator and Executor — schema changes affect both sides |
| `SuiteOperations` | The `*ExecEvent` implementations (file, registry, env, cert, driver, font, PowerShell...) | Shared execution logic used by the Executor |
| `Logger` | Common logging | Referenced everywhere, including the popups |
| `MSITools` / `MSIxTools` | MSI / MSIX inspection and handling | |
| `SystemTools` | Native helpers: robocopy wrapper, PowerShell invocation, environment refresh, native methods | |
| `UserTools` | Impersonation — launching processes as the logged-in user from an elevated/SYSTEM context | This is how the Executor shows popups in the user's session |
| `SuiteUITools` | UI helpers (image loading, shell/browser helpers) shared by the Avalonia apps | |
| `SuiteCreator.Tests` | xUnit tests for the Creator's project saving, build and import logic, the user popup, suite deferral and PowerShell | Runs without a visible UI; see [Tests and CI](#tests-and-ci) |

## How the runtime exes get into the Creator

This is the most important non-obvious wiring in the repo.

`SuiteExecutor`, `SuiteUserPopup`, `SuiteProgressPopup`, and `SuiteSfxStub` each have a `Properties/PublishProfiles/FolderProfile.pubxml` that publishes them **self-contained, win-x64, Native AOT** to `{project}\bin\publish\win-x64\net10.0-windows10.0.22000.0\`. AOT is used deliberately to keep the files small, because these exes get compiled into every built suite.

`SuiteCreatorAvalonia.Desktop.csproj` contains custom MSBuild targets (`CopyOtherPublishFilesOutput`, and a publish-time equivalent) that run after every build:

1. For each of the four runtime projects, check whether any file in it, or in a project it references, is newer than its published exe.
2. If so (or if it has never been published), run `dotnet publish ... /p:PublishProfile=FolderProfile` for it. Up-to-date ones are skipped, so a build with no runtime changes costs nothing extra.
3. Copy the published files (minus `.pdb` etc.) into a **`SuiteExec` subfolder** of the Creator's own output directory.

At runtime, `SuiteBuilder` reads everything it bundles from `{AppContext.BaseDirectory}\SuiteExec`.

> **Note:** the list of referenced projects each runtime exe depends on is written out in `SuiteCreatorAvalonia.Desktop.csproj` (the `Suite*Sources` items). If you add a project reference to one of the runtime projects, add that project's folder there too, or changes to it won't trigger a republish. To force a republish, delete that project's `bin\publish` folder and rebuild.

> **AOT gotcha:** because these projects are trimmed + AOT, reflection-heavy code needs care. The Avalonia popups keep a `TrimmerRootDescriptor.xml` to protect types the trimmer would otherwise strip. Test runtime changes against the *published* AOT output, not just an F5 debug build — trimming failures only show up in the published exe.

## What happens when a packager presses Build

All of this lives in `SuiteCreatorAvalonia/Services/SuiteBuilder.cs`:

1. The in-memory project is converted to a `SuiteExecConfig` (from `SuiteCreatorModels`) and serialised as JSON to `SuiteConfig.scfg` in a temp folder.
2. The Creator's `SuiteExec` folder (the Executor and its files, excluding the stub and popup exes) is robocopied into the temp folder.
3. Package installers, file-event payloads, scripts, certificates, drivers, fonts, etc. are copied in.
4. If a popup is enabled, a `Popup\` subfolder is created containing `SuiteUserPopup.exe`, `SuiteProgressPopup.exe`, `popconfig.json`, the suite logo, and the company logo.
5. The temp folder is zipped, and the zip is appended to a copy of `SuiteSfxStub.exe` with a trailer of `[zip bytes][int32 zip length][int32 magic 'SUFX']`. The zip is stored uncompressed. If the exe would exceed about 3.5 GB (Windows won't run one over ~4 GB), the zip is instead written to `<suite>.exe.suitedata` and the exe's trailer is `[utf8 file name][int32 name length][int64 zip length][int32 magic 'SUF3']`.
6. The result is a single exe (plus the data file for very large suites), and a detection rule string (a registry key under the suite's UpgradeCode with a `DisplayVersion` comparison) the packager pastes into their deployment tool.

## What happens on the target device

1. **`SuiteSfxStub.exe`** runs (elevated, from the deployment tool). It reads its own tail to find the zip (inside itself, or in the `.suitedata` file beside it) and extracts it to `%windir%\SuiteInstallerCache\{suiteGUID}` — a deliberately admin-only, hardened location, since everything the elevated Executor later runs comes from here. The `Popup` folder gets Users read/execute so the popup can run in the user's session. If the cache already holds a strictly newer version of the same suite, extraction is skipped.
2. The stub then **installs or updates** `SuiteExecutor.exe`, `SuiteUserPopup.exe`, and `SuiteProgressPopup.exe` into `%ProgramFiles%\SuiteExecutor`, keeping the newest version, and launches the installed Executor pointing at the extracted `SuiteConfig.scfg`. This install location is **shared across every suite on the machine** — it isn't per-suite. The stub compares its own extracted `SuiteExecutor.exe`'s file version against whatever is already installed there and only overwrites when its own build is newer (or the installed exe is missing entirely), then always launches whichever copy ends up newest. So an old suite deployed a year ago will happily update the shared runtime if it's the newest thing to run, and a newer suite deployed afterwards will update it again — the machine always ends up running the latest Executor code regardless of which suite last triggered the update, and every suite that runs picks up the same shared copy rather than its own bundled one. Because the popup exes (`SuiteUserPopup.exe`, `SuiteProgressPopup.exe`) are versioned independently of `SuiteExecutor.exe`, the stub separately SHA-256-hashes the installed vs. extracted popup exes and force-updates them (bypassing the version check) if they differ — so a popup-only fix ships even when the Executor's own version number hasn't moved.
3. **`SuiteExecutor`** takes over: acquires a mutex, works out the action (Deployment / Removal / Rollback), optionally registers a fail-safe scheduled task so an interrupted run restarts on next boot/logon, and evaluates the popup conditions (global admin condition first, then the per-suite condition — both PowerShell scripts that must output `$True`/`$False`).
4. If a popup should show, and **Pause during meeting** is enabled, the Executor first runs `SuiteUserPopup.exe --CheckMeetingStatus` — a headless mode that never shows a window, just queries WASAPI for whether any currently-active capture device (not just the system default - a call app can be pointed at any specific mic) has a live session, and exits 0/1/2 (not in use / in use / check failed). If in use, the Executor (`Suite.MeetingDetection.cs`) creates a repeating scheduled task (`SuiteMeetingWait_{UpgradeCode}`, if one doesn't already exist) that re-invokes the Executor with `--reminder` every minute for up to 4 hours, then exits 1602 immediately — the deployment tool is never kept waiting, since the actual rechecking happens via Task Scheduler's own repetition rather than the Executor blocking in place. Each `--reminder` recheck lands back in `ExecutePopup` (the same run mode the deferral mechanism already uses, which skips the deferral gate); if the mic is still in use it exits 1602 again immediately, otherwise it deletes the recheck task and continues. If a meeting runs past the 4-hour cap, the popup shows anyway as a fail-safe. Once clear, the Executor launches `SuiteUserPopup.exe` **as the logged-in user** (via `UserTools` impersonation, since the Executor itself runs elevated/SYSTEM) for the real popup. It reports back through exit codes: continue, device locked, error, defer (with a reminder time on stdout), or timer expired. A deferral schedules a reminder task and exits with 1602; the reminder task later re-runs the executor with `--reminder` so it proceeds instead of re-deferring.
5. The suite then executes: service/process closures, then stages of packages and events (implemented in `SuiteOperations`), with `SuiteProgressPopup.exe` showing progress if enabled. Finally it writes the detection registry key, drops uninstall media (the config plus the files a later uninstall needs, including those of any PowerShell or Executable event scheduled to run then), refreshes the environment if configured, and cleans up.

Useful Executor flags when debugging: `--debug` (debug builds only — waits in a loop until a debugger attaches, so you can F5-attach to a run started by the stub), `--reminder`, `--failsafe`, plus internal modes `--failsafe-unblock-all` and `--watch-pid`. `SuiteExecutor/DebugAssets` holds a sample `SuiteConfig.scfg` for running the Executor directly from the IDE.

## Tests and CI

Run the tests with:

```powershell
dotnet test SuiteCreator.Tests/SuiteCreator.Tests.csproj
```

Publishing the Desktop project (from Visual Studio or `dotnet publish`) runs them first, and a failing test stops the publish. The output lists every test by name with Passed, Failed or Skipped, so it doubles as a list of what is and isn't covered. A pass then prints `SuiteCreator.Tests passed (103 of 107, 4 skipped), continuing publish.` in the build output. A failure shows in the Error List as `SuiteCreator.Tests failed (1 of 107), publish stopped`, with the failing tests and their messages in the Output window. To skip the tests, pass `-p:SkipTestsOnPublish=true`.

The build and import tests call `SuiteBuilder.CreateSuiteExecConfig` and `SuiteImport.CreateProjectConfigAsync` directly, so no window, exe or bundled files are needed:

- **`BuildImportRoundTripTests`** fills every simple property of each event and package type with a non-default value, builds it, serialises it as `SuiteConfig.scfg`, imports it back and checks nothing was lost, including the settings of an MSI or MSIX rollback. Adding a property to a model without mapping it in `SuiteBuilder.cs` and `SuiteImport.cs` fails here. A property that is *meant* to differ, such as a bundled path, goes in that case's `NotRoundTripped` list with its reason.
- **`ProjectSaveLoadTests`** follows what an editor does: it adds each event and package through `SuiteCoreManager`, fills every simple property on the copy the editor is given, sends it back through the `Update` method, saves the `.sctp` project file and opens it in a fresh manager. A property missed in a model's `Clone` or `UpdateFrom`, or one that doesn't save, fails here. Build and popup settings, rule sets and the unsaved-changes flag are checked too. It doesn't check that each field in a window is bound to the right property. A property meant to be dropped goes in that case's `NotSaved` list with its reason.
- **`NoAdminPathsInBuiltConfigTests`** points every file-bearing event at a temp folder and checks the built config never mentions it, and that names needed for removal (`FontFileName`, `InfName`) are derived before the path is dropped.
- **`UserPopupUiTests`** opens the real `SuiteUserPopup` window in a headless (off-screen) Avalonia session and clicks its buttons. It checks the configured product, action and timer wording, that **Later** is hidden once no delays are left, the last-day notice, **Back** from the reminder picker, and the exit code for each outcome: Continue, a deferral (with the chosen time on stdout in the form `Suite.Popup.cs` parses) and a missing logo. The codes are compared with the executor's own `PopupExitType`, so the two can't drift apart. The timer running out and the session locking aren't covered.
- **`DeferralReminderTaskTests`** checks the `SuiteReminder_*` task the executor schedules after a deferral: the next reminder time (tomorrow if the chosen time has passed), the time and boot triggers and their 7-day expiry, running as SYSTEM, the command line for each action, escaping, and that the deferral check reads the trigger time back. One test really registers the task with Task Scheduler, reads it back and deletes it. It needs admin rights, so it shows as skipped in a normal run; to include it, run `dotnet test` from an elevated terminal.
- **`BundledFilePathTests`** checks that a file picked from a subfolder of a package or Executable event's files keeps that subfolder in the built config.
- **`ExecutableEventTests`** checks the working directory an Executable event runs in, including one that starts with a variable such as Program Files.
- **`MsiFileTests`** checks that the device and an import use the MSI, transforms, patch and rollback the packager picked, even with others in the same folder, that suites built before those names were stored still work, and that a script linked to the MSI runs in its rollback folder during a rollback.
- **`MsixTests`, `MsixVersionTests`** cover MSIX packages: which installed versions count as installed, that dependencies are bundled and found on the device, and rollback. `A_real_package_upgrades_rolls_back_and_uninstalls` builds and signs a real package with the Windows SDK and takes it through each step, checking the user's app data survives an upgrade and a forced version (a rollback removes the new version first, so it isn't kept there). It trusts a test certificate, so it only runs on GitHub Actions (`CiFact`). That run isn't SYSTEM, so registering for every signed-in user still needs testing on a device.
- **`UninstallMediaTests`** checks that scripts scheduled for uninstall still have their script file, supporting files and linked package once the suite's cache folder has gone, that a bundled exe and a package's own uninstall commands still run from there (a path with spaces), and that files from a previous version are cleared.
- **`ScriptPackageLinkTests`** checks which packages a script can be linked to and the files it sees, that a linked package can't be removed, and that an MSI's adjacent files option survives importing a built suite.
- **`PowerShellRuleTests`, `PowerShellRuleSetTests`, `PowerShellEventTests` and `PowerShellTestButtonTests`** cover PowerShell end to end. Rules run real Windows PowerShell 5.1 (`powershell.exe`) as the executor does: Boolean and String detection, multi-line output, a script that throws, temp-file cleanup, and AND/OR/group combinations in a rule set. The executor's event runner is checked for a missing script, and, in an elevated run, for arguments, the support folder as working directory, logged output, a linked file taking priority, a script linked to a package amending that package's files, and a non-zero exit failing the step. The creator's **Test** button runs Windows PowerShell 5.1 the same way, so it can't pass a script the device would fail; its tests check output, errors, exit codes, arguments, supporting files, that a script linked to a package only changes a copy of it, that PowerShell 7-only syntax fails, and that `Write-Host` lines show because a rule on the device reads them too. User-context events need SYSTEM, so they aren't covered.

Installing a real MSI isn't covered yet, nor is installing an MSIX as SYSTEM with several users signed in.

**Keeping the tests up to date.** A new simple property (string, bool, number, Guid or enum) on an existing event, package, `Build` or `Popup` model is tested automatically. A new event or package type makes `Every_project_event_and_package_type_has_a_round_trip_case` fail until you add it to `Cases`. These still need a manual update, and nothing fails to remind you:

- A new **complex property** (list, nested object, `Uri`, `VariableText` list): set a value for it in that case's `Create`, or it's only compared at its default.
- A new **file-bearing event or field**: add it to `NoAdminPathsInBuiltConfigTests`.
- A mapping that **depends on the action** (for example Cert keeps `Thumbprint` only for Remove): add a case for each action that maps differently.

`.github/workflows/ci.yml` runs on every push: it runs the tests, then builds the Desktop project in Release, which also AOT-publishes the four runtime exes, so trimming and AOT breaks show up in CI. GitHub's Windows runner is elevated, so the admin-only tests that skip in a normal local run do run there. The repository only allows actions pinned to a full commit SHA, so a `uses:` line needs the commit SHA with the release in a comment (e.g. `actions/checkout@3d3c42e… # v7.0.1`); a tag such as `@v4` fails before any step runs. Real install and removal on a device still need testing in a VM.

## Conventions & tips

- **Code style:** explicit type declarations over `var`; short type names with `using` directives rather than fully-qualified names; debug-only logic wrapped in `#if DEBUG`.
- **Schema changes:** anything in `SuiteCreatorModels` (especially `SuiteExecConfig`) is shared between the Creator (writer) and Executor (reader). Consider what an *older* installed Executor does with a config written by a *newer* Creator, and vice versa — the stub keeps the newest Executor version machine-wide across all suites.
- **Fail-safe philosophy:** the Executor consistently fails *open* — if a popup script errors, the popup is shown; if a popup can't be evaluated, the suite proceeds. When adding new checks, follow the same "don't strand the user, don't silently kill their apps" reasoning.
- **Creator settings:** per-user settings live in `%LocalAppData%\SuiteCreator\AppSettings.json`; admin-enforced settings come from an `AppSettings.json` next to the Creator exe and win over user settings (see the [admin guide](admin-guide.md)).
- **In-app help:** pages declare `services:Help.Title` / `services:Help.PageSummary` attached properties in XAML — keep these updated when changing a page, as they drive the built-in help overlay.
