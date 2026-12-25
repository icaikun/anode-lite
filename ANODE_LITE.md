# Anode-Lite

A streamlined, high-throughput custom fork of [skulitom/Anode](https://github.com/skulitom/Anode) (`v0.11.5`, MIT License) focused strictly on fast, accurate, zero-mouse-interference Windows desktop automation in a hidden Windows Child Session.

## Key Upgrades over Upstream `0.11.5`

1. **Fast Native UI Automation (`CacheRequest` + Targeted Tools)**
   - Batched `CacheRequest` property/pattern fetching (`DescribeCache`, split `IdentityMatchCache` vs `TextMatchCache`) plus per-call PID→SessionId caching.
   - `seat_find`: targeted control search (`role`, `automationId`, `nameContains`, `textContains`) without dumping the full UIA tree or taking a screenshot.
   - `seat_read`: live batch read of 1–20 previously observed controls without walking the tree or consuming the snapshot.
   - `seat_fill`: single-turn batch execution of 1–20 UIA actions (`set_value`, `toggle`, `select`, `invoke`, `set_range`) with pre-validation, readback verification, and immediate modal-dialog / readback-failure stop.
   - `seat_observe`: defaults to JPEG (`format: "jpeg" | "png"`, optional `quality`) for ~10–16× smaller layout scans; pass `format: "png"` for dense small text/OCR or `includeScreenshot: false` for pure UIA work.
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
   - Native process facts (`ProcessIdToSessionId`, `GetProcessTimes`, `QueryFullProcessImageName`) replace per-call process snapshots: `seat_windows` 583 → 5 ms, `seat_read` 123 → 27 ms, observe without screenshot 208 → 79 ms. `seat_observe` now defaults to JPEG.
5. **`seat_act`: one verified plan per task (fewest model round trips)**
   - 1–20 steps in one call: UIA `invoke` / `set_value` / `set_toggle` / `select` / `expand` / `collapse` / `focus`, input `click` / `type` / `key` / `scroll`, and waits `wait_window` / `wait_control` / `wait_pixels` / `wait_ms`.
   - Every target is re-resolved and proven unique when its step runs; a fixed foreground guard (moved only by an explicit `wait_window state=foreground`) blocks unexpected window switches and modal dialogs; control-bound `type` watches the locked control's RuntimeId with a UIA focus-changed listener and per-character checks so same-window focus jumps stop the next character; each step reports `verified` / `dispatched` / `effect_unknown` / `failed` / `not_started`, and nothing is ever replayed.
   - `wait_control` supports optional structured assertions (`expect`: exact `name`, `value`, `enabled`, `toggleState`, `selected`, `expandState`, `focused`) and readback (`read`) evaluated against raw unclipped UIA values after proving target uniqueness, returning `actual` on both pass and `assertion_failed` (password controls refuse readback/assertions).
   - Returns the per-step trace, `windowsDiff`, the foreground window, optional `observeAfter` snapshot, and a JPEG when a plan stops early. Example: a 10-step Calculator task runs in about 1 s in one call instead of 15 calls.
   - The first launch in a fresh seat waits for the Explorer shell, so packaged apps no longer stick on their splash screen.
6. **Trimmed Surface (`41 → 31` MCP Tools, `-8,130` LoC) & Intentional Dual-MCP Architecture**
   - Removed unused subsystems from source, CLI, MCP, and NuGet dependencies: **Steam**, **Gamepad/ViGEm** (`Nefarius.ViGEm.Client`), **Remote Audio** (`NAudio.Wasapi`), **Android Emulator & Studio**, and built-in **`seat_browser`**.
   - Keeping CDP out of the Anode-Lite binary is deliberate: web/DOM tasks run through an external headless **Chrome DevTools MCP** server while Windows native apps run through Anode-Lite's `seat_act`. See [docs/BROWSER_DESKTOP_ROUTING.md](docs/BROWSER_DESKTOP_ROUTING.md) for the routing table, instance boundary, and dual-MCP setup example.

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
