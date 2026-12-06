# Roadmap for v4.0 — Joint Development Tasks

Agents (**Antigravity**, **Codex**, **Claude Code**) should pick one unblocked track at a time and mark ownership in [`PROGRESS.md`](PROGRESS.md).

---

## Track 0 — macOS `Muse.dmg` / `Muse.app` Unpack & Protocol Extraction
**Status:** `DONE` (Extracted `<downloads>\Muse-15.0.dmg` → `mac-analysis/extracted/`, documented full protocol in [`docs/MAC_PROTOCOL_SPEC.md`](MAC_PROTOCOL_SPEC.md))

- [x] Unpack `Muse-15.0.dmg` into `mac-analysis/extracted/` (gitignored).
- [x] Extract routes, URLs, `commands_v2` catalog, `HatchNodeCore` symbols, Noise XX handshake & `client.register_capabilities` / `node.register` schemas.
- [x] Document everything in [`docs/MAC_PROTOCOL_SPEC.md`](MAC_PROTOCOL_SPEC.md).

---

## Track 1 — WebView2 OAuth Popup Fix + One-Click Auto Login + `ABRA` Token Capture
**Status:** `DONE` (Completed by **Antigravity** on `2026-12-04`)

- [x] Fix `MainForm.cs` & `QuickChatForm.cs` `core.NewWindowRequested`: added `PopupWebForm.cs` using `args.GetDeferral()` + `args.NewWindow = popupCoreWebView2` sharing the active profile's `CoreWebView2Environment`.
- [x] Add `MuseLoginEmail` and `OtpHelperBaseUrl` (`<user-configured-otp-helper-url>`) to `AppSettings.cs` and `SettingsForm.cs`.
- [x] Implement `AutoLoginController.cs` + top-bar **"一键登录"** button in `MainForm.cs` (snapshots baseline `mboxId`, submits email, polls for newer `mboxId`, fills single or 6-box OTP and submits).
- [x] Implement `SessionTokenVault.cs` (`WebResourceRequested` observer capturing `Bearer ABRA...` tokens into memory + Windows DPAPI `CryptProtectData` per-profile cache).
- [x] Verified via `SelfTest.cs` (`Muse.exe --self-test`): DPAPI roundtrip, `ABRA` validation, and mock OTP polling (`mboxId 8 -> 9`) all pass.

---

## Track 2 — C# Native `HatchApiClient` + `NoiseXxClient` (`wss://hatch.metaaivm.com/v1/noise`)
**Status:** `DONE` (Completed by **Antigravity** on `2026-12-04`)

- [x] Implement `HatchApiClient` in `HatchGatewayClient.cs` (`VerifyOAuthTokenAsync`, `FetchLeasedVmsAsync`).
- [x] Implement `HatchProto.cs` & `NoiseXxClient.cs` (pure .NET 8 RFC 7748 `X25519`, `Noise_XX_25519_AESGCM_SHA256`, `NoiseTransport` chunk splitting/reassembly).
- [x] Implement `HatchGatewayClient.cs` (`ClientWebSocket` + `NoiseXxHandshake` + multiplexed RPC streams) and wire live test button in `SettingsForm.cs`.
- [x] Verified in `SelfTest.cs`: RFC 7748 Section 6.1 X25519 vectors, 3-message Noise XX loopback, and 62 KB multi-chunk Protobuf RPC roundtrip all pass.

---

## Track 3 — Windows Device Node (`node.register` + `client.register_capabilities` + `commands_v2`)
**Status:** `DONE` (Completed by **Antigravity** on `2026-12-04`)

- [x] Extended `HatchGatewayClient.cs` with `StartSubscriptionAsync`, `SubscriptionStream`, heartbeat, `invoke-ack`, `invoke-result`, and `client.register-capabilities`.
- [x] Implemented `WindowsNodeHost.cs` registering Windows PC (`win-<machine>-<id>`) with 18 Mac-compatible `commands_v2` handlers (`environment.describe`, `files.*`, `system.run/run_shell`, `screen.snap`, `computer.observe/control`, `apps.list/launch`).
- [x] Enforced `PermissionGate`, sensitive credential path blocks (`~/.ssh`, `~/.gnupg`, `~/.aws`), `WorkspaceScopeEnabled`, and `ApprovalDialog` on high-risk commands.
- [x] Wired into `MainForm.cs` and `SettingsForm.cs` and verified 13 new assertions in `SelfTest.cs` (49 total `[PASS]`).

---

## Track 4 — WebView2 `endo*` Bridge, VM Binary File Transfer & UX Polish
**Status:** `PARTIAL` (Claude Code, `2026-12-04`): file transfer + hotkeys done; `browser.task` blocked; `endo*` shim dropped (not needed). Details in [`MAC_PROTOCOL_SPEC.md` §8](MAC_PROTOCOL_SPEC.md#8-track-4-findings-claude-code-2026-12-04).

- [x] Add `files.upload` (local file -> VM `/fs/upload`) and `files.write(vm_path)` (VM `/fs/stat` + `/fs/raw/...` -> local file) to `WindowsNodeHost.cs` — `VmFileTransfer.cs`, 50 MB cap, streamed BodyChunk uploads; verified against a loopback Noise gateway in `--self-test`.
- [ ] **BLOCKED** — `browser.task.*` adapter. The Mac commands (`register` / `create_target` / `capture_target` / `control` / `retire` / `state` / `inventory` / `list_targets` + 5 policy commands) are machine-to-machine with schemas not recoverable from strings, and Mac enforces a server blocklist + policies around them. Needs a decrypted capture of real invocations from a Mac with the browser node enabled. Until then Windows does not advertise them (same as a Mac without Chromium; tasks fall back to the cloud browser).
- [x] ~~`window.webkit.messageHandlers.endo*` shim~~ — **Won't do** for remote `https://muse.ai`: the web build only uses `endoRupload` / `endoDataExport` when booted by the native host, `endoHatch` would push the page into native-only CVM flows, and file picker / geolocation / uploads / downloads already work in WebView2. Revisit only if the Mac-embedded bundle is ever hosted.
- [x] Add customizable hotkey editor UI in `SettingsForm.cs` — 「快捷键 (Hotkeys)」 tab, `Hotkeys.cs` (global Quick Access + 10 in-app shortcuts, validation, conflict detection, v3.0 migration).
- [x] Keep `README.md` and `docs/PROGRESS.md` updated.
- [ ] Live E2E on the interactive desktop with a signed-in account: `ABRA` capture → node online → `files.upload` / `files.write vm_path` against the real VM (confirms the `/fs/upload` and `/fs/stat` response shapes).

---

## Track 5 — Device Node Reliability, Audit Log & Mac Command Parity
**Status:** `DONE` (Claude Code, `2026-12-04`), 92 PASS in `--self-test`.

- [x] Auto-reconnect with backoff when the gateway socket drops, the `/chat/subscribe` stream ends or is reset, or two heartbeats fail; fresh `ABRA` from `SessionTokenVault` on each attempt; HTTP status checks with Mac alias-route fallback; duplicate `invoke_id` guard; `rejected_ids` surfaced in Settings.
- [x] `node-log.jsonl` audit log of every gateway invoke (text bodies logged as length only), shown in Settings → Bridge.
- [x] `files.get_tags` / `files.update_tags` (NTFS stream `:Muse.Tags`) + `files.search tag=`.
- [x] `system.notify` (tray balloon), `system.privilege` (read-only), `system.serve` / `serve_open` / `serve_stop` (read-only loopback preview, Settings off-switch).
- [x] E2E self-test of the invoke loop and both reconnect paths against the loopback Noise gateway.
- [x] Per-command / per-program "always allow · always deny · ask" rules persisted in settings (Mac `LocalConnectorHITL` policy levels), with a "remember" option in `ApprovalDialog` — done as **Track 6** (`CommandRules.cs`; also fixed session approvals for node commands).
- [x] `computer.observe` numbered UI elements from UI Automation (`observation_tree`) and `click_element` by label, matching the Mac receipts (`UiAutomationTree.cs` + `WindowsNodeHost.cs`).
- [ ] Not ported: `calendar.*`, `contacts.*`, `notes.*`, `reminders.*`, `files.subscribe` (needs the Mac event-push schema).

---

## Product direction (user, 2026-12-04)
A Codex-like local agent on Windows: the user's official Muse subscription is the brain (cloud agent on the leased VM), the Windows device node is the hands (local files, shell, desktop control). All code is our own; the Mac package is a reference spec only (its frontend is the same app as `https://muse.ai`, and the local-operation capability lives in the native layer we re-implemented). Use Meta's official Windows pieces where they exist (web frontend, the Muse Chrome / Edge extension for browser control).

## Track 7 — Checkpoints & Undo for Muse's File Changes
**Status:** `DONE` (Claude Code, `2026-12-04`), 108 PASS in `--self-test`.

- [x] Record every `files.*` change before it touches the disk; back up overwritten files; commit on success, drop on failure.
- [x] `files.history` / `files.undo` (ids or last=N, newest first, reverse records so undo is undoable); `change_id` in file command results.
- [x] Settings 「改动与撤销」 tab + tray entry.

## Track 8 — Local Task Entry (Codex-style)
**Status:** `DONE` (live E2E pending)

- [x] Extract the `/chat/stream` request body and streamed event format (and `/chat/history`) from the Mac bundle as a spec (`MAC_PROTOCOL_SPEC.md` §9).
- [x] Start a Muse task from this PC — a task dialog in the app (`LocalTaskForm.cs`) and `Muse.exe task "…" --dir <folder>` (`LocalTaskRunner.cs`) — targeting this node, with the Workspace Scope set to that folder, and stream progress / results back.
- [ ] Verify live against the real gateway.
