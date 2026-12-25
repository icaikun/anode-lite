# Browser + Desktop Dual-MCP Routing (Chrome DevTools MCP + Anode-Lite)

Anode-Lite deliberately **does not embed a browser engine or CDP client**. Its job is one thing: driving Windows desktop applications inside an isolated background Child Session without taking over the user's real mouse, keyboard focus, or visible screen.

For web pages, DOM manipulation, network inspection, and console diagnostics, pair Anode-Lite with an external **Chrome DevTools MCP** server (or Playwright). Both run as standard MCP servers side by side under the same agent (Codex, Claude Code, etc.) with zero desktop interference.

```text
                       AI Agent (Codex / Claude Code)
                                    │
             ┌──────────────────────┴──────────────────────┐
             │                                             │
   Chrome DevTools MCP                              Anode-Lite MCP
   (external headless CDP)                     (Windows Child Session)
             │                                             │
   • DOM / a11y uid snapshots                  • seat_act (UIA + input + waits)
   • fill_form / click / wait_for              • wait_control expect & read
   • network / console / JS                    • native dialogs & desktop apps
             │                                             │
   Isolated headless Chrome                     Hidden Windows Child Session
```

## 1. Routing Decision Table

Always pick the lowest-overhead, highest-determinism layer:

| Task | Use | Why |
|---|---|---|
| Files, builds, APIs, scripts, structured data | Shell / CLI / API | Deterministic, zero GUI overhead |
| Web forms, DOM reads, SPA navigation, page state | **Chrome DevTools MCP** | Direct CDP/a11y tree, batched `fill_form`, `wait_for`, no pixel clicking |
| Network requests, console errors, JS evaluation | **Chrome DevTools MCP** | Native DevTools protocol access |
| Native Windows apps (Win32, WPF, WinForms, UWP) | **Anode-Lite (`seat_act`)** | Background Child Session, UIA uniqueness + foreground guard + `wait_control` assertions |
| OS file pickers, Windows dialogs, cross-app desktop flows | **Anode-Lite (`seat_act`)** | Runs inside the seat without moving the main mouse |
| Web flows requiring a headed browser or OS dialog handoff | **Headed browser launched inside the seat** | Launch via `seat_run` with an isolated `--user-data-dir` (never the user's daily profile) |

## 2. Important Instance Boundary

**An external headless Chrome managed by Chrome DevTools MCP is NOT the same browser instance as a browser running inside the Anode seat.**

- Do not assume cookies, tabs, or open dialogs are shared between the two.
- Pick a single browser owner per task flow:
  - Pure web tasks → `chrome_devtools_headless` only.
  - Web + Windows native dialog handoff (e.g., uploading via an OS file picker or interacting with a desktop companion app) → start a dedicated browser with an isolated `--user-data-dir` inside the seat, or handle the web leg via API/CDP and the desktop leg via `seat_act`.
- Never attach to or overwrite the user's daily browser profile.

## 3. Example Dual-MCP Configuration (Codex `config.toml`)

Replace placeholder paths with your local installation paths. Do not share the user's default Chrome profile directory.

```toml
[mcp_servers.anode]
command = "C:\\path\\to\\anode-lite\\anode.exe"
args = ["mcp"]
tool_timeout_sec = 420

[mcp_servers.chrome_devtools_headless]
command = "npx"
args = [
  "-y",
  "chrome-devtools-mcp@latest",
  "--headless",
  "--isolated",
  "--no-usage-statistics",
  "--no-performance-crux"
]
```

*(If you install `chrome-devtools-mcp` locally to avoid `npx` startup overhead, point `command` to `node` and the first `args` entry to the actual entry script listed in your installed package's `package.json` `bin` field.)*

## 4. Round-Trip Minimization Guidelines

Model round trips dominate wall-clock time; keep each layer in fewest-turns mode:

- **Chrome DevTools MCP**:
  - Prefer `take_snapshot` (`verbose: false`) over `take_screenshot`.
  - Batch inputs with `fill_form`; set `includeSnapshot: true` on the final action of a turn to avoid a separate snapshot call.
  - Wait for page state with `wait_for` rather than polling.
- **Anode-Lite (`seat_act`)**:
  - Look once (`seat_windows` / `seat_find` / `seat_observe`), then execute 1–20 steps in a single `seat_act` plan.
  - Prefer `set_value` over `type` for long or exact text fields (instant write + readback verification).
  - Verify outcomes inside the same plan with `wait_control` + `expect` / `read` (exact `name`, `value`, `enabled`, `toggleState`, `selected`, `expandState`, `focused`) instead of relying on `wait_pixels` alone or adding a follow-up `seat_read` turn.
  - For durable backend effects (saved files, database writes, remote jobs), verify the underlying file or API directly rather than relying solely on a UI status banner.
