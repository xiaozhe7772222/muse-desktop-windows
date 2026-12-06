# AGENTS.md — Muse Desktop for Windows (Multi-Agent Collaboration Guide)

**Workspace Root:** `<workspace-root>\muse-desktop-windows`  
**Collaborators:** Antigravity, OpenAI Codex, Anthropic Claude Code  
**Current Version:** `v3.0.0` (`win-x64` self-contained .NET 8 WinForms + WebView2)  
**Target Milestone:** `v4.0.0` — Full Windows native parity with official macOS `Muse.app` (Noise gateway, Device Node `commands_v2` / `device.invoke`, OAuth popup & automated login, WinCUA).

---

## 1. Read First (Every Agent Session)

Before writing code, read these files in order:
1. [`docs/PROGRESS.md`](docs/PROGRESS.md) — Current status, what is already built/verified, and who owns what.
2. [`docs/ARCHITECTURE_AND_FINDINGS.md`](docs/ARCHITECTURE_AND_FINDINGS.md) — Complete reverse-engineering notes on macOS `Muse.app`, `muse.ai` live DOM, `hatch-api.meta.ai`, `Noise_XX_25519_AESGCM_SHA256`, Meta `metacua`, and Windows pitfalls.
3. [`docs/ROADMAP_V4_TASKS.md`](docs/ROADMAP_V4_TASKS.md) — Claimable tasks (Track 0 – Track 4) with clear acceptance criteria.
4. [`mac-analysis/README.md`](mac-analysis/README.md) — Drop-zone instructions for the macOS `Muse.dmg` / `.app` package once provided by the user.

---

## 2. Critical Environment & Build Rules (Do NOT Violate)

1. **Always use the .NET 8 SDK under `%LOCALAPPDATA%`**, NOT bare `dotnet`:
   - Bare `C:\Program Files\dotnet\dotnet.exe` only has .NET 6 and will fail or target the wrong SDK.
   - Use: `"$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"` (SDK `8.0.428`), or simply run:
     ```powershell
     powershell -ExecutionPolicy Bypass -File .\scripts\build-and-test.ps1
     ```
2. **Builds never close the user's installed Muse**:
   - The user runs Muse from `%LOCALAPPDATA%\Programs\MuseDesktop` via the Desktop / Start menu `Muse.lnk` created by `scripts\install-local.ps1`.
   - `scripts/build-and-test.ps1` stops only a `Muse.exe` started from `publish-x64` (it locks those binaries); `--self-test` skips the single-instance lock and uses its own ports, so it runs next to the installed app.
   - `build-and-test.ps1 -Install` (or `install-local.ps1`) updates the installed copy and shortcuts; it first asks the installed Muse to quit (`Muse.exe --exit`). Only run it when the user wants the new build installed.
3. **WinForms + WPF Implicit Using Trap**:
   - `MuseDesktop.csproj` enables `<UseWindowsForms>true</UseWindowsForms>` AND `<UseWPF>true</UseWPF>` (required for `System.Windows.Automation`).
   - **Never** add `using System.Windows;` or `using System.Windows.Controls;`.
   - Keep the `<Using Remove="..." />` block in `MuseDesktop.csproj` intact so `Form`, `Button`, `Label`, `Panel`, `Point`, `Size`, `Color`, `Clipboard`, `Application`, and `MessageBox` remain unambiguous.
4. **Keep `win-x64` `SendInput` Struct Layout = 40 bytes**:
   - `WinCuaEngine.INPUT` MUST include `MOUSEINPUT`, `KEYBDINPUT`, and `HARDWAREINPUT` in `InputUnion` so `Marshal.SizeOf<WinCuaEngine.INPUT>() == 40` on 64-bit Windows. `SelfTest.cs` asserts this on every run.
5. **WebView2 Shared Environment Rule**:
   - `MainForm` and `QuickChatForm` must share the exact same `CoreWebView2Environment` instance per profile (`%LocalAppData%\MuseDesktop\Profiles\<profile>`) so cookies/login state stay synced without `ERROR_BUSY`.
6. **Headless Terminal Limitation**:
   - Agent terminal shells run without an interactive desktop DC, so `Graphics.CopyFromScreen` throws `Win32Exception` (`The handle is invalid`) inside `run_command`. `SelfTest.cs` logs `[SKIP-HEADLESS]` in non-interactive sessions; always report exact test scope honestly and never fake screenshots.
7. **Security & Privacy Hygiene**:
   - Never hardcode user emails, passwords, OTP codes, `ABRA` tokens, or bridge tokens in source code or docs.
   - Never bypass CAPTCHAs or anti-bot challenges.
8. **High-DPI layouts (the user's screen runs at 150 %)**:
   - Forms built in code write sizes in 96-DPI units and must set `AutoScaleDimensions = new SizeF(96F, 96F)` and `AutoScaleMode = AutoScaleMode.Dpi` between `SuspendLayout()` and `ResumeLayout(false); PerformLayout();` — without the resume, WinForms never scales and text overflows (see `SettingsForm`, `ApprovalDialog`). ListView columns are not scaled: set them with `LogicalToDeviceUnits` on `Load`. Labels that may contain `&` need `UseMnemonic = false`.
   - `ModernButton` paints an opaque background itself; never rely on transparent painting (it showed stale pixels from the shared double buffer).
   - Check layouts without clicking: `publish-x64\Muse.exe --ui-snapshot <folder>` renders every Settings tab (top and scrolled to the end) and the approval dialog to PNG at the real DPI, off-screen.

---

## 3. Codebase Map

| File | Responsibility |
| --- | --- |
| `Program.cs` | Entry point, `--self-test` runner, single-instance `Mutex` + Named Pipe (`MuseDesktop_IPC_v3`) activation |
| `MainForm.cs` | Win11 dark shell, sidebar, `muse.ai` ↔ `meta.ai` toggle, multi-profile WebView2, global `RegisterHotKey` + rebindable in-app shortcut map, tray, Bridge & Auto-Login wiring |
| `PopupWebForm.cs` | Child WebView2 popup window preserving `window.opener` and sharing active `CoreWebView2Environment` for OAuth |
| `AutoLoginController.cs` | Optional login with a user-configured email (`MuseLoginEmail`) + OTP helper (`OtpHelperBaseUrl`, empty by default); polling skips stale `mboxId` |
| `SessionTokenVault.cs` | Captures `Bearer ABRA...` tokens from WebView2 requests and persists per-profile via Windows DPAPI |
| `HatchProto.cs` | Zero-dependency Protobuf wire codec for `hatch.noise` (`NoiseFrame`, `ServiceRequest`/`Response`, `ServiceFrame`) |
| `NoiseXxClient.cs` | Pure .NET 8 RFC 7748 `X25519`, `Noise_XX_25519_AESGCM_SHA256`, and chunked `NoiseTransport` |
| `HatchGatewayClient.cs` | `HatchApiClient` (`hatch-api.meta.ai`) & `HatchGatewayClient` (`wss://hatch.metaaivm.com/v1/noise` + SSE/NDJSON subscriptions; `RequestAsync` streams large bodies as BodyChunks, idle timeout + response cap + stream Reset; encrypt+send under one lock for nonce order) |
| `WindowsNodeHost.cs` | Registers Windows PC as an official Muse Device Node & executes 28 `commands_v2` commands under `PermissionGate`; supervisor reconnects with backoff (socket loss / ended event stream / failed heartbeats); `WindowsNodeHostOptions` holds UI hooks and test seams |
| `NodeAuditLog.cs` | `node-log.jsonl` record of every gateway invoke (text bodies logged as length only, 5 MB rollover) |
| `NodeSystemCommands.cs` | `FileTags` (NTFS `:Muse.Tags` stream for `files.get_tags` / `files.update_tags`) and `WindowsPrivilege` (`system.privilege`) |
| `LocalPreviewServer.cs` | `system.serve*`: read-only loopback static server (Host-header check, no dot-files / traversal / links) and its registry |
| `VmFileTransfer.cs` | `files.upload` (local → `POST /fs/upload`) and `files.write` `vm_path` (`/fs/stat` + `GET /fs/raw/...` → local), 50 MB cap |
| `Hotkeys.cs` | `HotkeyCatalog` (rebindable actions + defaults), `HotkeyParser` (parse/format/validate/conflicts), `HotkeyBox` capture control |
| `QuickChatForm.cs` | Floating companion window (global hotkey, default `Ctrl+Shift+Space`) sharing active WebView2 profile |
| `SettingsForm.cs` | 5-tab dark config UI: 3-tier Permissions (+ serve switch, saved command rules), Profiles & Ports, Bridge Console & WinCUA runner (+ node log), Hotkeys editor, file changes & undo |
| `AppSettings.cs` | JSON settings model (`%LocalAppData%\MuseDesktop\settings.json`) |
| `PermissionGate.cs` | `Off` / `ReadOnly` / `ReadAndInteract` enforcement + Workspace folder sandbox + Approval gate (`ApproveForSession`) |
| `FileCheckpoints.cs` | Checkpoints for Muse's `files.*` changes (backups, change records, undo with reverse records) behind `files.history` / `files.undo` and the Settings 「改动与撤销」 tab |
| `CommandRules.cs` | Remembered `AlwaysAllow` / `AlwaysDeny` rules per device command (per program for `system.run`), stored in `AppSettings.CommandRules` |
| `ApprovalDialog.cs` | Topmost 60s countdown human-in-the-loop confirmation dialog; "记住选择" turns an answer into a saved rule |
| `WinCuaEngine.cs` | Windows native port of Meta MIT `metacua` (`0..1000` coords, `SendInput`, batch actions, Muse Spark loop) |
| `BridgeServer.cs` | Authenticated local HTTP/JSON server (`:8765`), files/exec/UIA/WinCUA routes, audit log (`bridge-log.jsonl`) |
| `BridgeApps.cs` | DaVinci Resolve (Studio Python / Free Lua) & Adobe Express routes |
| `ExpressForm.cs` | Bridge-owned Adobe Express WebView2 window |
| `DwmHelper.cs` | Windows 11 `DwmSetWindowAttribute` dark titlebar/corners + `ThemeColors` + icon font resolver |
| `ModernButton.cs` | Rounded custom-painted dark theme button |
| `SelfTest.cs`, `SelfTest.Track4.cs` – `SelfTest.Track7.cs`, `SelfTest.FakeGateway.cs` | Automated headless verification suite (`Muse.exe --self-test`); `FakeNoiseGateway` is a loopback Noise XX gateway (reconnects, event push, dropped sockets) used for VM file-transfer and device-node E2E |
| `helpers/`, `lua/` | DaVinci Resolve helper Python & Lua scripts |

---

## 4. Multi-Agent Handoff Protocol

When finishing a task:
1. Run `powershell -ExecutionPolicy Bypass -File .\scripts\build-and-test.ps1` and ensure **0 warnings, 0 errors** and `SelfTestExitCode: 0`.
2. Update `docs/PROGRESS.md` with:
   - Agent name + timestamp
   - Files changed & summary
   - Exact build/test output observed
   - Next unblocked task from `docs/ROADMAP_V4_TASKS.md`
3. Do not delete or revert another agent's documented changes without recording why in `docs/PROGRESS.md`.
4. **Git & publication:** `origin` is the upstream `treshepard/muse-desktop-windows` repository: never push to it. Local commits made before the 2026-12-06 sanitization pass contain local paths, a private OTP helper URL / mail domain, a machine hostname and personal VM / node IDs, so never push the raw `dev/v4-windows-node` history anywhere public. Public releases are cut as a single orphan commit from the sanitized tree and pushed to the downstream repository only (see [`CLAUDE.md`](CLAUDE.md)).
