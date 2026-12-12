# High-Priority Remediation Plan

Status: In progress
Scope: Planning only; no production-code changes are included with this document.

## Objective

Resolve the release-blocking reliability issues identified in the August 2026 review and the December 2026 `v1.1.2` follow-up review while keeping
each change set small enough to implement, test, and revert independently.

The work is intentionally split into separate batches. Complete one batch at a time unless the next
batch explicitly depends on it.

## Priority and Delivery Order

| Order | Batch | Primary risk addressed | Size | Depends on |
|---|---|---|---|---|
| 0 | Regression baseline | Changes cannot be verified safely | S | None |
| 1 | Linux USB event and watcher lifecycle | Missed events and orphaned processes | M | Batch 0 |
| 2 | Configuration and Settings safety | Corrupt configuration and UI crashes | M | Batch 0 |
| 3 | Safe DDC process execution | Hung or accumulating `ddcutil` processes | M | Batch 1 |
| 4 | Stable monitor identity | Rules target stale or incorrect monitors | L | Batches 1–3 |
| 5 | Follow-up concurrency and performance | Reordering, memory growth, and UI stalls | M | Batches 1–3 |
| 6 | CI, code hygiene, and same-major updates | CI coverage, dead code, and patch/deprecated packages | S | Batch 0 |
| 7 | Major upgrades (Avalonia 12 and xUnit v3) | Legacy major framework and test runner lines | M | Batch 6 |

Recommended first delivery: Batches 0 and 1. They remove the most immediate Linux correctness and
resource-lifecycle risks without changing the configuration schema.

## Rules for the Implementing Agent

- [ ] Read `.github/copilot-instructions.md`, `docs/COMMENT_STYLE_GUIDE.md`, and
      `docs/NAMING_CONVENTION.md` before editing code.
- [ ] Check `git status --short` and preserve unrelated user changes.
- [ ] Implement only one numbered batch per commit or pull request.
- [ ] Add or update automated tests before marking a batch complete.
- [ ] Run the verification commands listed in that batch.
- [ ] Update this checklist and record any intentional scope changes.
- [ ] Do not mark an item complete when only the happy path has been tested.

## Batch 0: Establish a Regression Baseline

Goal: Create a small test project that can exercise parsing, persistence, cancellation, and lifecycle
logic without launching the Avalonia UI or accessing physical hardware.

### Tasks

- [x] Add a test project to the solution.
- [x] Add test fixtures for representative `udevadm monitor --udev --property` output.
- [x] Add a fake `IUsbWatcher` that records `Start`, `Stop`, and `Dispose` calls.
- [x] Add a fake `IMonitorController` that can delay, fail, and record concurrent calls.
- [x] Add temporary-directory helpers for `ConfigStore` tests.
- [x] Confirm the existing project still builds without analyzer errors being promoted unexpectedly.

### Acceptance Criteria

- [x] Tests run without a display server, USB device, monitor, WMI, or `ddcutil`.
- [x] `dotnet test --no-restore` succeeds on Linux.
- [x] `dotnet build --no-restore` succeeds with zero compiler warnings.

## Batch 1: Fix Linux USB Events and Watcher Lifecycle

Goal: Deliver every Linux USB event exactly once and deterministically stop the watcher when
monitoring stops or the application exits.

Relevant files:

- `Linux/LinuxUsbWatcher.cs`
- `ViewModels/MainWindowViewModel.cs`
- `App.axaml.cs`
- `Abstractions/IUsbWatcher.cs`

### Event Parsing Tasks

- [x] Extract event-block parsing from the live process-reading loop so it can be tested separately.
- [x] Treat a blank line as the end of the current `udevadm` event.
- [x] Flush the current event when a new header arrives, but do not emit the same block twice.
- [x] Flush a complete final event when stdout reaches EOF.
- [x] Ignore the startup banner and malformed property lines safely.
- [x] Verify add and remove events preserve `DEVPATH`, VID, PID, serial, and device type filtering.

### Lifecycle Tasks

- [x] Make the application explicitly own and dispose `MainWindowViewModel` or its watcher.
- [x] Stop and dispose the watcher from the desktop lifetime exit path before dispatcher teardown.
- [x] Cancel and dispose `_monitoringToggleCts` during shutdown.
- [x] Prevent initialization from starting a watcher after shutdown has begun.
- [x] Make `LinuxUsbWatcher.Start` exception-safe: publish `_process`, `_cts`, and `_readTask` fields
      only after startup succeeds.
- [x] Make `Stop` safe when the child process never started or already exited.
- [x] Drain or redirect stderr so the child process cannot block on a full error pipe.
- [x] Clear stale `_knownDevices` state at the appropriate restart boundary.

### Required Tests

- [x] One add event followed by a blank line is emitted immediately.
- [x] Add and remove events are not delayed until the following header.
- [x] EOF flushes one complete event and ignores an incomplete event.
- [x] Calling `Start`, `Stop`, and `Dispose` repeatedly is safe.
- [x] A simulated process-start failure does not poison the next `Start` attempt.
- [x] Application exit disposes the watcher exactly once.
- [x] Shutdown racing with initialization does not restart monitoring.

### Acceptance Criteria

- [ ] No `udevadm monitor` process remains after a normal application exit.
- [ ] Plugging or unplugging one device triggers its matching rule without requiring another event.
- [ ] Monitoring can be enabled and disabled repeatedly without exceptions or stale events.
- [x] Batch 0 and Batch 1 tests pass.

## Batch 2: Make Configuration and Settings Failure-Safe

Goal: Preserve the previous valid configuration when a save is interrupted, and prevent Settings
I/O failures from escaping through the generated asynchronous command.

Relevant files:

- `Config/ConfigStore.cs`
- `App.axaml.cs`
- `ViewModels/MainWindowViewModel.cs`
- `ViewModels/SettingsWindowViewModel.cs`
- `Views/SettingsWindow.axaml.cs`
- `Properties/Resources.resx`
- `Properties/Resources.zh-Hant.resx`

### Atomic Save Tasks

- [x] Serialize to a uniquely named temporary file in the same directory as `config.json`.
- [x] Flush and close the temporary file before replacing the destination.
- [x] Atomically replace or overwrite the destination only after serialization succeeds.
- [x] Remove the temporary file after cancellation or failure.
- [x] Preserve the previous valid file when serialization, flushing, or replacement fails.
- [x] Serialize an immutable snapshot so caller mutations cannot alter an in-progress save.
- [x] Consolidate startup synchronous configuration loading into `ConfigStore.Load()` so `App.axaml.cs` does not duplicate JSON deserialization logic.
- [x] Document that the current `SemaphoreSlim` protects only one `ConfigStore` instance.
- [x] Decide whether to enforce a single PortPilot process or add an interprocess save lock (implemented a companion `.lock` file lock in `ConfigStore.SaveAsync` plus a shared `ConfigStore` instance in `App`).

### Settings Tasks

- [x] Disable Save until asynchronous Settings initialization completes.
- [x] Catch JSON, I/O, permission, and cancellation failures in `SaveAsync`.
- [x] Keep the Settings window open after a failed save.
- [x] Show a localized failure message instead of allowing the exception to reach the UI context.
- [x] Add matching English and Traditional Chinese resource keys.
- [x] Avoid restarting the application unless the configuration save completed successfully.
- [x] Synchronize updated `Language` back into `MainWindowViewModel`'s in-memory `_config` after a successful Settings save so later main-window saves do not overwrite the new language when restart is deferred.

### Required Tests

- [x] A successful save produces valid JSON that can be loaded immediately.
- [x] A canceled save leaves the previous file byte-for-byte unchanged.
- [x] A failed replacement leaves the previous file loadable and removes the temporary file.
- [x] Concurrent saves through one store produce a complete last-writer result.
- [x] Settings reports a corrupt-file or permission failure without closing or throwing.
- [x] Saving a new language in Settings without restarting is preserved when `MainWindowViewModel` subsequently saves configuration.
- [x] English and Traditional Chinese resource files contain identical keys.

### Acceptance Criteria

- [x] No failure path truncates the last known-good configuration.
- [x] No Settings save exception reaches the dispatcher as an unhandled exception.
- [x] Restart is offered only after a confirmed language save.
- [x] Batch 0 and Batch 2 tests pass.

## Batch 3: Bound and Serialize DDC Process Execution

Goal: Ensure every Linux DDC command finishes, fails, or is terminated within a bounded period, and
ensure rule processing cannot launch conflicting commands for the same monitor.

Relevant files:

- `Linux/LinuxMonitorController.cs`
- `ViewModels/MainWindowViewModel.cs`
- `Abstractions/IMonitorController.cs`

### Process Tasks

- [x] Build arguments with `ProcessStartInfo.ArgumentList` instead of a combined argument string.
- [x] Validate Linux runtime bus addresses before passing them to `ddcutil`.
- [x] Add a configurable, conservative timeout for detect and set operations.
- [x] On cancellation or timeout, kill the entire child process tree when supported.
- [x] Await process exit and both redirected stream readers during cleanup.
- [x] Preserve stderr and exit code in a typed failure result or exception.
- [x] Do not swallow `SetInputSourceAsync` failures inside `LinuxMonitorController`.
- [x] Make the caller display failure rather than `Command sent` or `Rule applied`.

### Concurrency Tasks

- [x] Serialize DDC operations per runtime monitor address.
- [x] Decide and document whether a newer event cancels or queues behind an older event (newer commands on the same bus queue behind the active command rather than aborting an in-flight I²C VCP transaction; distinct buses execute in parallel).
- [x] Coalesce redundant requests that target the same monitor and input source.
- [x] Ensure the synchronization primitive is disposed during application shutdown.

### Required Tests

- [x] A successful fake process returns stdout and exit code zero.
- [x] A nonzero exit returns stderr to the caller.
- [x] A hung fake process is killed after timeout.
- [x] Canceling the last caller terminates the child and both readers finish before process disposal.
- [x] Canceling one of two coalesced requests lets the other caller finish without killing the shared process.
- [x] Two commands for one monitor never execute concurrently.
- [x] Commands for different monitors follow the documented concurrency policy.
- [x] UI status never reports success after a failed DDC command.

### Acceptance Criteria

- [x] No test can leave a child process behind.
- [x] Every DDC call has a bounded completion path.
- [x] Rapid USB events cannot create an unbounded number of `ddcutil` processes.
- [x] Batch 0, Batch 1, and Batch 3 tests pass.

## Batch 4: Introduce Stable Monitor Identity

Goal: Persist a hardware-oriented identity and resolve it to the current Windows handle or Linux bus
at execution time.

This is the largest batch and should be delivered separately because it changes the configuration
model and requires migration behavior.

Relevant files:

- `Abstractions/Models.cs`
- `Abstractions/IMonitorController.cs`
- `Config/AppConfig.cs`
- `Windows/WinMonitorController.cs`
- `Linux/LinuxMonitorController.cs`
- `ViewModels/MainWindowViewModel.cs`

### Design Tasks

- [ ] Separate stable identity from runtime address in `MonitorInfo`.
- [ ] Define a stable fingerprint based on the best available manufacturer, model, serial, and EDID
      data; do not use `HMONITOR`, physical index, or I²C bus as persisted identity.
- [ ] Define how duplicate monitors without unique serial numbers are represented and rebound.
- [ ] Resolve the stable identity to the current HMONITOR/physical index or I²C bus immediately
      before executing a command.
- [ ] Return an explicit not-found or ambiguous-monitor failure instead of silent success.
- [ ] Re-resolve monitors after Windows display changes and Linux topology changes.
- [ ] Preserve the default monitor selection (e.g., `Monitors[0]`) when restoring `LastSelectedMonitorId` does not match any currently detected monitor instead of overwriting `SelectedMonitor` with `null`.
- [ ] Update `RulesDisplay` to fall back to legacy `UsbTriggerRule.Action` fields so older configurations do not render blank monitor or action columns.

### Migration Tasks

- [ ] Add an explicit configuration schema version.
- [ ] Continue reading legacy `monitorId` values without silently mapping them to a different device.
- [ ] Mark unresolved legacy rules as requiring user rebind.
- [ ] Preserve VID, PID, and input-source actions during migration.
- [ ] Save the new schema only after a user-confirmed or unambiguous migration.
- [ ] Add localized UI text for unresolved or ambiguous monitor bindings.

### Required Tests

- [ ] A runtime handle or bus change still resolves to the same stable monitor.
- [ ] A missing monitor returns a visible failure.
- [ ] Duplicate identical monitors do not bind arbitrarily.
- [ ] Legacy configuration loads without data loss.
- [ ] Unresolvable legacy rules remain visible and do not execute against another monitor.
- [ ] A migrated configuration round-trips through save and load.

### Acceptance Criteria

- [ ] No persisted rule contains an HMONITOR value, physical-monitor index, or Linux bus number as
      its sole identity.
- [ ] Topology changes cannot silently redirect a rule to another monitor.
- [ ] Existing users receive a safe migration or an explicit rebind request.
- [ ] All prior batch tests continue to pass.

## Batch 5: Follow-Up Concurrency and Performance

Goal: Complete the medium-priority work that interacts with the high-priority fixes.

### Tasks

- [x] Replace monitoring toggle fire-and-forget callbacks with one serialized, cancelable state
      transition pipeline.
- [x] Persist the confirmed watcher state after the latest transition.
- [x] Process USB rule events through a bounded `Channel` or equivalent single-consumer queue.
- [x] Define overflow behavior and coalesce stale add/remove transitions.
- [x] Remove the unbounded `RecentUsbEvents` collection.
- [x] Move Windows WMI and Linux `udevadm info --export-db` scans off the UI thread.
- [x] Measure idle CPU before and after changing the one-second WMI polling queries.
- [x] Remove the ineffective `AppDomain.UnhandledException` suppression and handle cancellation at
      the originating task or dispatcher boundary.
- [x] Align the four core Avalonia packages using one version property. Keep the separately
      published DataGrid on its compatible 11.3 patch as documented below.
- [x] Enable a focused CI analyzer set for disposal, async correctness, and process handling.
- [x] Keep the transition cancellation source alive until its owner finishes. Capture tokens
      before dispatching work and remove the per-toggle dispatcher callback.
- [x] Roll back a failed start without scheduling a stop that overwrites the error status.
- [x] Log the detected monitor ID and name in `MainWindowViewModel.RefreshMonitorsAsync`.
- [x] Dispose each `ManagementBaseObject` yielded by `WinUsbWatcher.GetConnectedDevicesAsync()`.
- [x] Update `LinuxUsbWatcher.GetConnectedDevicesAsync()` to use `ProcessStartInfo.ArgumentList` and a bounded timeout when moving it off the UI thread.
- [x] Unsubscribe `vm.PropertyChanged` and dispose `_trayIcon` in `AvaloniaTrayController.Dispose()`.
- [x] Set `UseShellExecute = false` in `AppRestart.RestartApplication()` so relaunching the binary works reliably on Linux.

### Acceptance Criteria

- [x] A rapid monitoring-toggle test always converges on the final requested state.
- [x] Rapidly toggling monitoring or disposing during a pending toggle never throws `ObjectDisposedException`.
- [x] Watcher startup failure preserves the visible error `Status` while reverting the toggle state.
- [x] USB event storms have bounded memory and task counts.
- [x] Initial device scanning does not block the UI dispatcher.
- [x] Idle CPU and memory remain stable during an extended monitoring run (Windows watcher
      sample below).

### Implementation and verification notes (2026-12-13)

- The switch, tray and startup share one transition loop. Each monitoring session owns a
  128-entry queue. Coalesce pending changes by device ID and direction, keeping the latest
  occurrence in order. Evict the oldest pending entry on overflow. A stop discards pending
  entries and cancels the active rule. Debug logging retains 200 lines.
- The initial inventory runs off the UI thread. Linux uses a ten-second timeout and allows
  up to two more seconds to drain the process and streams. Windows checks cancellation
  between WMI calls. An inventory failure still allows live monitoring.
- The [NuGet DataGrid index](https://api.nuget.org/v3-flatcontainer/avalonia.controls.datagrid/index.json)
  lists 11.3.13 as the highest 11.3 release. The four core packages share 11.3.23.
  Keep this patch difference to avoid downgrading core packages or starting Batch 7.
- The tests cover 1,000 rapid toggles, cancellation during scan and save, simultaneous
  watcher and persistence failures, delayed session callbacks, and a 10,000-event burst
  with the first rule blocked. CI checks the Release build with warnings treated as errors.
- Local verification on .NET SDK 10.0.401 produced zero warnings in Debug and Release.
  All 94 tests passed in Debug and in five consecutive Release runs, including 49 new
  cases since the 45-test baseline at `b0835df`.

#### Windows idle measurements

On Windows build 26300 with 16 logical processors, compare two one-second subscriptions
(A) with a single filtered one-second subscription (B). Each trial had four seconds of
warm-up and 30 seconds of sampling. CPU is the combined share of machine capacity used
by all `WmiPrvSE` processes, so other WMI clients can affect the readings.

| Trial order | A | B | B | A | No subscription |
|---|---:|---:|---:|---:|---:|
| CPU | 2.91% | 1.41% | 1.43% | 2.89% | 0.03% |

Mean WMI host CPU fell from 2.90% to 1.42% in this comparison. A separate .NET 10
Release harness ran the Windows watcher for 300 seconds after a five-second warm-up,
sampling every 30 seconds. The initial scan took 343 ms. The harness used 0.0033% of
machine CPU on average, excluding WMI hosts. Private bytes ranged from 8.23 to 8.69 MiB.
Handle count rose from 295 to 345 and dropped to 285 after forced garbage collection.
Repeated stop, restart and disposal succeeded.

These observations cover the idle watcher on one Windows machine. Full desktop soak
testing, physical USB event delivery on both platforms and a Linux hardware run remain
manual checks.

## Batch 6: CI, Code Hygiene, and Same-Major Dependency Updates

Goal: Add automated test verification to CI, clean up dead code and project configuration inconsistencies, and update packages within the current major versions.

Relevant files:

- `.github/workflows/publish.yml`
- `PortPilot-Project.csproj`
- `tests/PortPilot.Tests/PortPilot.Tests.csproj`
- `Properties/PublishProfiles/For Windows.pubxml`
- `Views/MainWindow.axaml`
- `ViewModels/MainWindowViewModel.cs`

### Tasks

- [x] Add a `dotnet test` step to `.github/workflows/publish.yml` before packaging and releasing.
- [x] Update same-major NuGet packages: `Avalonia`, `Avalonia.Desktop`, `Avalonia.Themes.Fluent`, and `Avalonia.Fonts.Inter` (`11.3.20` -> `11.3.23`), `System.Management` (`10.0.11` -> `10.0.16`), `Microsoft.NET.Test.Sdk` (`17.14.1` -> `17.14.2`), and `xunit.runner.visualstudio` (`3.1.4` -> `3.1.5`).
- [x] Remove deprecated `Avalonia.Diagnostics` (currently unused because `AttachDevTools()` is never called) or replace it with `AvaloniaUI.DiagnosticsSupport`.
- [x] Remove unused dead code (`SwitchInputAsync`, `CanSwitchInput`, and unused resource keys if confirmed unnecessary) and explicitly set `Mode=OneWay` on the `DebugLogText` binding in `Views/MainWindow.axaml`.
- [x] Guard `MainWindowViewModel` initialization with `Design.IsDesignMode` so the Avalonia designer does not run real configuration, WMI, or `udevadm` calls.
- [x] Merge the duplicate `Windows_NT` and non-`Windows_NT` `PropertyGroup` blocks in `PortPilot-Project.csproj`.
- [x] Align `Properties/PublishProfiles/For Windows.pubxml` (`win-x86`) with CI (`win-x64`), and remove tracked `.csproj.user` / `*.pubxml.user` files from Git while ensuring `.gitignore` ignores them.

### Acceptance Criteria

- [x] `dotnet test` runs in CI before packaging.
- [x] `dotnet list PortPilot-Project.slnx package --vulnerable --include-transitive` reports zero vulnerabilities.
- [x] `dotnet list PortPilot-Project.csproj package --deprecated --include-transitive` reports zero deprecated packages.

## Batch 7: Major Framework Upgrades (Avalonia 12 and xUnit v3)

Goal: Upgrade Avalonia UI and the xUnit test stack to their latest major versions without breaking existing behavior.

Relevant files:

- `PortPilot-Project.csproj`
- `tests/PortPilot.Tests/PortPilot.Tests.csproj`
- `ViewModels/MainWindowViewModel.cs`
- `App.axaml`
- `Views/*`

### Tasks

- [ ] Upgrade `Avalonia`, `Avalonia.Desktop`, `Avalonia.Themes.Fluent`, and `Avalonia.Fonts.Inter` to `12.2.1`, and `Avalonia.Controls.DataGrid` to `12.1.2`.
- [ ] Migrate clipboard calls (`MainWindowViewModel.CopyDebugLogAsync` / `IClipboard.SetTextAsync`) to Avalonia 12's `IAsyncDataTransfer` / `DataTransfer` APIs and address any remaining Avalonia 12 breaking changes.
- [ ] Optionally evaluate switching from `<FluentTheme />` to Avalonia 12.2+'s `Fluent2Theme`.
- [ ] Migrate `tests/PortPilot.Tests` from deprecated `xunit` `2.9.3` to `xunit.v3` (along with compatible `Microsoft.NET.Test.Sdk` `18.x` and `xunit.runner.visualstudio` `4.x`).

### Acceptance Criteria

- [ ] `dotnet build` and `dotnet test` pass with zero warnings and zero deprecated packages across the entire solution.
- [ ] Manual smoke test confirms main window, Settings dialog, MessageBox, DataGrid, clipboard copy, light/dark themes, localization, and system tray all work properly on Windows and Linux.

## Final Verification Checklist

- [x] Run `dotnet restore` when package or project files change.
- [x] Run `dotnet build --no-restore`.
- [x] Run `dotnet test --no-restore`.
- [ ] Verify that the full Release suite passes in GitHub Actions on Ubuntu after the DDC cancellation test fix.
- [ ] Publish and smoke-test Windows x64 standalone output.
- [ ] Publish and smoke-test Linux x64 standalone output.
- [ ] Verify add and remove rules on real hardware for both platforms.
- [ ] Verify normal exit, tray exit, restart, and OS-session shutdown paths.
- [ ] Verify configuration recovery after forced termination during a save.
- [ ] Confirm `git status --short` contains only the intended batch changes.
- [x] Update this document, the developer guide, and release notes with completed behavior.

## Completion Record

Use this section to hand work between agents.

| Batch | Status | Commit or PR | Notes / remaining work |
|---|---|---|---|
| 0 | Complete | `11ff3ce` | Added a headless xUnit regression project with fixtures, fakes, and temp config support. |
| 1 | Implemented | `fbc0938` | Automated tests pass; Linux hardware smoke tests remain. Release notes: `v1.1.2.md`. |
| 2 | Complete | `be3f28e` | Atomic snapshot saves, companion `.lock` interprocess coordination, Settings error handling, deferred-restart language sync, and I18N parity tests complete. |
| 3 | Complete | `ed6c713` | Bounded `ddcutil` process execution via `ArgumentList`, bus validation, `DdcCommandException`, per-bus queue serialization with redundant request coalescing, and shutdown disposal complete. |
| 4 | Not started | | |
| 5 | Implemented | `fix: serialize monitoring transitions and bound USB event processing` | Serialized monitoring, bounded USB rules, background scans, WMI measurements, tray/restart cleanup and CI analyzers. See the Batch 5 verification notes for hardware coverage. |
| 6 | Complete | `78b34f3` | Added CI `dotnet test` gate, updated same-major NuGet packages, removed deprecated `Avalonia.Diagnostics` and dead code/resources, added `Design.IsDesignMode` guard, and aligned `win-x64` publish profiles. Release notes: `v1.1.3.md`. |
| 7 | Not started | | |
