# Anode-Lite

A streamlined, high-throughput custom fork of [skulitom/Anode](https://github.com/skulitom/Anode) (`v0.11.5`, MIT License) focused strictly on fast, accurate, zero-mouse-interference Windows desktop automation in a hidden Windows Child Session.

## Key Upgrades over Upstream `0.11.5`

1. **Fast Native UI Automation (`CacheRequest` + Targeted Tools)**
   - Batched `CacheRequest` property/pattern fetching (`DescribeCache`, split `IdentityMatchCache` vs `TextMatchCache`) plus per-call PID→SessionId caching.
   - `seat_find`: targeted control search (`role`, `automationId`, `nameContains`, `textContains`) without dumping the full UIA tree or taking a screenshot.
   - `seat_read`: live batch read of 1–20 previously observed controls without walking the tree or consuming the snapshot.
   - `seat_fill`: single-turn batch execution of 1–20 UIA actions (`set_value`, `toggle`, `select`, `invoke`, `set_range`) with pre-validation, readback verification, and immediate modal-dialog / readback-failure stop.
   - `seat_observe`: adds optional `format: "jpeg" | "png"` and `quality` (keeps PNG default while enabling ~10–16× smaller JPEG layout scans).
2. **Warm Reusable `DesktopWorker`**
   - Single lazy persistent worker process on a dedicated windowless **MTA** thread, isolated under an `ExecutionJobObject` (`KILL_ON_JOB_CLOSE`), with unified queue+execution deadlines, generation-bound timeout termination, streaming response size limits, continuous stderr draining, and rotation limits (200 requests / 60 s idle / 15 min lifetime / 256 MiB private memory).
   - `seat_window` remains on a one-shot worker to avoid any `AttachThreadInput` state contamination.
3. **Batched Visual Input + Layout Guard**
   - `seat_screenshot`: supports optional regional crop/zoom (`x`, `y`, `width`, `height`) and returns a deterministic `frameId` layout fingerprint.
   - `seat_click`: supports optional `frameId` Layout Guard (`gui_frame_stale` rejection if layout changed).
   - `seat_sequence`: single-turn 1–15 step mouse/keyboard chain (`click`, `move`, `type`, `key`, `scroll`, `wait`) with all-or-nothing pre-validation, `frameId` pre-check, fail-closed `stopOnWindowChange` / modal-dialog brake (checked between steps, between double-click presses, and before every typed character), and optional final JPEG/PNG screenshot + structured failure details.
4. **Hot-Path & Transport Optimizations**
   - `seat_wait`: zero public snapshot registration/cloning on missed polls.
   - `seat_capabilities`: lightweight `16×16` `corner_patch` capture probe without full-screen scaling or PNG encoding.
   - `AnodeDaemon`: direct independent pipe connection for `shutdown` so stop bypasses queued requests.
   - `RdpViewer`: lightweight `PerformanceFlags` (`0xA5`: disables wallpaper, menu animations, and cursor shadow while preserving theming, full-window drag, and font smoothing).
5. **Trimmed Surface (`41 → 30` MCP Tools, `-8,130` LoC)**
   - Removed unused subsystems from source, CLI, MCP, and NuGet dependencies: **Steam**, **Gamepad/ViGEm** (`Nefarius.ViGEm.Client`), **Remote Audio** (`NAudio.Wasapi`), **Android Emulator & Studio**, and built-in **`seat_browser`** (use headless Chrome DevTools MCP or Playwright for web automation).

## Optional Startup Isolation Helper (`tools/console-only/ConsoleOnly.cs`)

Windows Child Sessions sign into the current user's desktop and may launch `HKCU\Run` startup apps a second time. `tools/console-only/ConsoleOnly.cs` is a tiny (~8.5 KB) zero-dependency `.NET Framework 4.8` WinExe wrapper that checks `SessionId == WTSGetActiveConsoleSessionId()` and `GetSystemMetrics(SM_REMOTESESSION) == 0`, skipping heavy desktop auto-start apps inside Child Sessions while preserving normal boot behavior on the physical console.

## Build & Self-Test

```powershell
# Build & run local self-test (no live seat required)
dotnet build src\Anode\Anode.csproj -c Debug
src\Anode\bin\Debug\net10.0-windows\win-x64\anode.exe selftest --quick | Out-Host

# Publish single-file self-contained Release binary
dotnet publish src\Anode\Anode.csproj -c Release -r win-x64 --self-contained true -o dist-lite
dist-lite\anode.exe selftest --quick | Out-Host
```
