# Architecture & Reverse-Engineering Findings (Mac Muse vs Windows)

This document captures everything already researched and verified so **Antigravity**, **Codex**, and **Claude Code** do not repeat basic reconnaissance.

---

## 1. Why the Original `treshepard` Windows Approach Failed in Real Use

1. **Inverted Network Model**:
   - `treshepard/muse-desktop-windows` starts a passive local HTTP listener on `127.0.0.1:8765` and expects the user to configure **Tailscale + Windows OpenSSH Server** so Meta's cloud VM can reach back into the laptop.
   - Without Tailscale/SSH, `https://muse.ai` running inside WebView2 has **zero access** to local Windows files or apps.
   - Meanwhile, our v3.0 `WinCuaEngine` Muse Spark runner requires a separate `CuaApiKey` (`https://api.meta.ai/v1`), which ignores the user's existing official Muse account quota.
2. **WebView2 OAuth / Popup Friction**:
   - `MainForm.cs` currently intercepts `CoreWebView2.NewWindowRequested` with `args.Handled = true; core.Navigate(args.Uri);`, which breaks `window.opener` callbacks on Meta OAuth / popup verification flows.
   - Logging in requires switching to an external OTP lookup site unless automated inside the client.

---

## 2. How Official macOS `Muse.app` Actually Works

Verified via public protocol documentation (`pwardle/not-a-mused` `notamused.py`) and live `https://muse.ai/` inspection:

### 2.1 High-Level Stack
- **Shell**: Native **AppKit + SwiftUI** wrapping **WKWebView** (NOT Electron; ~16 MB beta, Apple Silicon / macOS 15+).
- **No Tailscale / No SSH Needed**: The Mac client opens an **outbound** encrypted WebSocket connection to the user's cloud Linux VM and registers itself as a **Device Node**.

### 2.2 Cloud VM & Noise Gateway Protocol
1. **Account & VM Lease REST Endpoints** (`https://hatch-api.meta.ai`):
   - Auth header: `Authorization: Bearer ABRA...` (`valid_abra`: prefix `ABRA`, len 20–4096).
   - `GET /hatch/verify_oauth_token` → returns account identity (`abra_user_id`, etc.).
   - `GET /hatch/fetch_leased_vm` → returns JSON array of VM leases (`vm_name`, `vm_auth_token`, `default`).
2. **Noise Encrypted WebSocket Gateway**:
   - URL: `wss://hatch.metaaivm.com/v1/noise?vm_id=<vm_name>&auth_token=<vm_auth_token>&app_id=endo-macos&request_id=<uuid>`
   - Handshake: **`Noise_XX_25519_AESGCM_SHA256`**
     - 3-message XX handshake (`e`, `e + ee + s(encrypted) + es + payload`, `s(encrypted) + se + b""`).
     - AES-256-GCM uses a **big-endian 64-bit counter** with 4 zero-byte prefix (`b"\0"*4 + counter.to_bytes(8, "big")`).
     - Server payload protobuf field `2` (`rv_state`) and field `3` (`nonce`, 32 bytes) detect confidential VMs vs standard VMs.
     - Final split via `HKDF-SHA256(chaining_key, b"")` → `(send_key, recv_key)`.
   - Transport & HTTP-over-Protobuf Framing:
     - `transport`: field `1` = `chunk_id` (int), field `2` = `index` (int), field `3` = `count` (int), field `4` = `envelope` (bytes).
     - `envelope`: field `2` = `frame` (bytes) (daemon service = `0` default).
     - `frame`: field `1` = `stream_id` (int), field `2` = `request` (bytes).
     - `request`: field `1` = `method` (string), field `2` = `path` (string), repeated field `3` = `header` (`field 1 = key`, `field 2 = value`, incl. `x-app-id`, `x-request-id`, `accept-language`), field `4` = `body` (bytes), field `5` = `1`.
3. **Confirmed Gateway RPC Routes**:
   - `POST /api/nodes/list` → lists registered devices on the account (`node_id`, `display_name`, `online`, `commands_v2` dictionary).
   - `GET /api/session/list` & `GET /api/session/list/<session_id>` → chat sessions & completion status.
   - `GET /chat/history?session_id=...&limit=80&transcript_mode=messages` → `chat_events` (`seq`, `event_name`, `role`, `display_text`, attachments under `sandbox://workspace/...` or `sandbox://uploads/...`).
   - `POST /chat/stream` → submit prompts with `message`, `node_id`, `session_id`, `capabilities`, `timezone`.
   - `GET /fs/raw/workspace/...` & `/fs/raw/uploads/...` → fetch generated files/images.
4. **Device Node Capabilities (`commands_v2` / `device.invoke`)**:
   - Known commands observed in `notamused.py`: `environment.describe`, `camera.snap`, `system.notify`, `files.write`, plus 50+ commands advertised by Mac `Muse.app`.
   - **What is still unknown until we inspect the Mac `Muse.dmg` binary**:
     - Exact Protobuf/RPC frame format used by `Muse.app` to **register itself** as an online node (`daemon_service != 0` or `/api/nodes/register`?) and receive inbound `device.invoke` tool calls.
     - Complete list & JSON parameter schemas of all 50+ `commands_v2` handlers in `Muse.app`.
     - Exact OAuth / `ABRA` token exchange flow used by native desktop vs web `muse.ai`.

---

## 3. Live `https://muse.ai/` Web App Findings

Inspected directly in an authenticated browser session on `2026-12-04`:

1. **CSP & Network Origins** (from HTTP response headers of `https://muse.ai`):
   - `connect-src` includes `wss://gateway.meta.ai`, `wss://edge-chat-latest.meta.ai`, `wss://edge-chat.meta.ai`, `wss://shortwave.meta.ai`, `ws://localhost:7700`.
2. **Exact Logged-In DOM Selectors**:
   - **Composer `<textarea>`**: `textarea[data-hatch-composer-prehydration-input="true"][aria-label="消息"]` (NOT `contenteditable`; React-controlled `<textarea>`).
   - **Hidden File Input**: `input[type="file"][multiple].sr-only`
   - **Attachment Button**: `button[aria-label="附加文件"][data-pel-click="chat_tap_attachment"]`
   - **Dictation Button**: `button[aria-label="语音输入一条消息"][data-pel-click="chat_tap_dictation"]`
   - **Send Button** (only mounted when textarea has text and not streaming): `button[aria-label="发送"][data-pel-click="chat_send_message"]`
   - **Stop Button** (mounted while streaming): `button[aria-label="停止"]`
   - **Chat Log**: `div[role="log"][data-hatch-chat-column="true"]`
   - **Message Items**: `[data-message-item="true"][data-message-role="user"|"assistant"]`
3. **Settings UI Structure**:
   - Tabs: `通用`, `浏览器`, `连接器`, `钱包`, `安全凭证存储库`, `权限`, `消息渠道`, `设备`, `数据控制`, `帮助与支持`, `法律信息`, `退出`.
   - `权限` exposes `连接器`, `网站`, `空间`, `定时任务`, `直接网络协议`.
   - `下载Muse应用` in Windows/Chrome UA points to `https://muse.ai/chrome-extension`.
4. **Automated Email OTP Helper API** (user-provided helper service):
   - Endpoint: `GET <OtpHelperBaseUrl>/api/code?email=<encoded_email>`
   - Supports custom user-configured email domain and helper endpoint (`AppSettings.OtpHelperBaseUrl`).
   - Returns JSON:
     ```json
     {
       "ok": true,
       "account": "<prefix>@example.com",
       "status": "code",
       "code": "682008",
       "mail": {
         "mboxId": 8,
         "subject": "Usa el código 682008 para iniciar sesión",
         "sender": "notification@email.meta.com",
         "recipient": "<prefix>@example.com"
       }
     }
     ```
   - **Important**: Always record the initial `mboxId` before requesting a new login code on `muse.ai`, then poll until `mboxId` increases (or a newer email arrives) so we never submit a stale OTP!

---

## 4. Reference Repositories Studied

- **`treshepard/muse-desktop-windows`** (MIT — our base repo): WinForms + WebView2 + `TcpListener` Bridge (:8765) + Windows UIA + DaVinci Resolve / Adobe Express helpers.
- **`meta-models/meta-model-cookbook`** (`03_use_cases/13_macos_cua/metacua.md`, MIT): Official Meta `computer.computer` / `computer.stop` normalized `0..1000` CUA spec — ported into `WinCuaEngine.cs`.
- **`pwardle/not-a-mused`** (`notamused.py`): Documents `hatch-api.meta.ai`, `wss://hatch.metaaivm.com/v1/noise`, `Noise_XX_25519_AESGCM_SHA256`, Protobuf RPC framing, `/api/nodes/list`, `/chat/stream`, `/chat/history`.
- **`whxjwksjs/muse-windows`**: Electron wrapper ideas we already ported to C# (site toggle, profiles, zoom, clipboard-to-clip, microphone permission grant).
