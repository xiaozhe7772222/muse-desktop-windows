# macOS `Muse.app` v15.0 Protocol & Architecture Specification

**Source Analyzed:** `<downloads>\Muse-15.0.dmg` (extracted to `mac-analysis/extracted/`, HFS+ build timestamp `2026-12-03`, `CFBundleIdentifier: com.meta.endo`, `CFBundleShortVersionString: 15.0`, `CFBundleVersion: 1129989343`).  
**Supporting Artifacts:** See `mac-analysis/extracted_routes.txt`, `mac-analysis/extracted_urls.txt`, and `mac-analysis/extracted_commands.txt`.

---

## 1. Bundle & Native Architecture

`Muse.app` is a **universal (arm64 + x86_64) native Swift/AppKit application** (`MacOS/Muse`, ~172 MB) paired with:
- A bundled **44.6 MB single-file React frontend** (`Resources/hatch/index.html`) + `Resources/hatch/metaconfig.json` + 40+ locale JSON packs (`zh_CN.json`, `en_GB.json`, etc.).
- Native Swift modules inside `MacOS/Muse` (e.g. `HatchNodeCore`: `NodeRegistrar`, `NodeDispatcher`, `NodeEventStream`, `NodeCommandActivityRegistry`, `NodeHistoryStore`, `NodeSyncSerializer`).
- Helper executables: `EndoCrashpadHandler`, `EndoLockedUseGuardian`, `EndoLockedUseInstaller`, `EndoLockedUseAuthorization.bundle`.
- Notably, `zh-Hans.lproj/Localizable.strings` already contains Windows strings (e.g. Windows Hello passkey & Windows Microphone privacy settings), confirming the React/product layer is designed to be cross-platform once a Windows native host bridges the OS APIs.

---

## 2. Authentication & Cloud VM Bootstrap

### 2.1 Auth & Session Endpoints
- Base hosts: `https://auth.meta.com`, `https://auth.muse.ai`, `https://hatch-api.meta.ai`, `https://api.meta.ai`
- Native / WebView auth routes found in binary:
  - `/hatch/auth/start`, `/hatch/auth/login_options`, `/hatch/auth/send_otp`, `/hatch/auth/confirm_otp`
  - `/hatch/auth/confirm_password`, `/hatch/auth/confirm_passkey`, `/hatch/auth/two_factor`, `/hatch/auth/two_factor/send_code`
  - `/hatch/auth/sso_exchange`, `/hatch/auth/dbl_login`, `/hatch/refresh_access_token`
  - `https://auth.meta.com/hatch/session/bootstrap/` (form POST bootstrap into `https://muse.ai/?hatch_aymh_complete=1`)
  - `https://muse.ai/?source=desktop_app`
- OAuth Token check & VM lease (`Authorization: Bearer ABRA...`):
  - `GET https://hatch-api.meta.ai/hatch/verify_oauth_token`
  - `GET https://hatch-api.meta.ai/hatch/fetch_leased_vm` → returns VM lease (`vm_name`, `vm_auth_token`, `default`).

---

## 3. Noise Gateway Transport (`wss://hatch.metaaivm.com/v1/noise`)

1. **WebSocket URL:**
   `wss://hatch.metaaivm.com/v1/noise?vm_id=<vm_name>&auth_token=<vm_auth_token>&app_id=endo-macos&request_id=<uuid>`
2. **Noise Handshake:**
   - Cipher suite: `Noise_XX_25519_AESGCM_SHA256`
   - Proof domain tags in binary: `hatch.noise-auth.key.v1`, `hatch.noise-auth.vm-proof.v1`, `hatch.noise-auth.client-proof.v1`.
   - AES-GCM nonce: 4 zero bytes + 8-byte big-endian counter.
   - Split keys: `HKDF-SHA256(chaining_key, b"")` → `(send_key, recv_key)`.
   - Reference client implementations exist in BOTH `pwardle/not-a-mused/notamused.py` AND `Resources/hatch/index.html` (around offset `17275922`, using WebCrypto `HMAC-SHA256` + `X25519` + `AES-GCM`).
3. **Protobuf HTTP-over-Noise Framing:**
   - `transport`: `{ 1: chunk_id (varint), 2: index (varint), 3: count (varint), 4: envelope (bytes) }`
   - `envelope`: `{ 2: frame (bytes) }` (service `0` = daemon, or `"sentinel"` for egress permissions)
   - `frame`: `{ 1: stream_id (varint), 2: request (bytes) }`
   - `request`: `{ 1: method (string), 2: path (string), 3: repeated header { 1: key, 2: value }, 4: body (bytes), 5: 1 }`
   - `index.html` also reveals `streamMode: 'subscription'` (for `/chat/stream`, `/chat/subscribe`, `/api/fs/subscribe`, `/api/computer/subscribe`, etc.).

---

## 4. Device Node & Client Capabilities RPC Protocol

Extracted directly from `Resources/hatch/index.html` (offsets `16362952`–`16366500`, `18225392`, `18275045`, `24197000`–`24202500`):

### 4.1 Persistent Node Endpoints (used by `HatchNodeCore` & `settings.devices`)
| RPC Method | HTTP Method | Path | Aliases |
| --- | --- | --- | --- |
| `node.list` | `POST` | `/api/nodes/list` | `/nodes/list` |
| `node.register` | `POST` | `/api/nodes/register` | `/nodes/register` |
| `node.heartbeat` | `POST` | `/api/nodes/heartbeat` | `/nodes/heartbeat` |
| `node.unpair` | `POST` | `/api/nodes/unpair` | `/nodes/unpair` |
| `node.rename` | `POST` | `/api/nodes/rename` | — |
| `node.disconnect` | `POST` | `/api/nodes/disconnect` | `/nodes/disconnect` |
| `nodes.sync` | `POST` | `/nodes/sync` | `/api/nodes/sync` |
| `nodes.invoke_ack` | `POST` | `/nodes/invoke-ack` | — |
| `nodes.invoke_result` | `POST` | `/nodes/invoke-result` | — |

**Example `node.register` request payload (observed in `index.html @ 18275045`):**
```json
{
  "node_id": "<unique-device-id>",
  "display_name": "<machine-display-name>",
  "platform": "windows",
  "commands_v2": {
    "ping": { "description": "Connection liveness check" }
  }
}
```

### 4.2 Session-Scoped Client Capability Registration (`noiseOnly: true`)
| RPC Method | HTTP Method | Path | Notes |
| --- | --- | --- | --- |
| `client.register_capabilities` | `POST` | `/client/register-capabilities` | Registers `capabilities.device_commands` on active Noise connection |
| `client.invoke.result` | `POST` | `/client/invoke-result` | Replies `{ invoke_id, ok, payload_json | error }` |

**`client.register_capabilities` payload shape (observed in `index.html @ 18225392` & `24197000`):**
```json
{
  "client_id": "<client-id>",
  "platform": "web",
  "display_name": "Muse Windows",
  "version": "1",
  "capabilities": {
    "data_sources": {},
    "device_commands": {
      "<command_id>": {
        "description": "...",
        "required": {},
        "optional": {},
        "permissions": [],
        "datatype": "",
        "timeout_ms": 25000
      }
    },
    "hatch_app_commands": {},
    "rendering": {}
  },
  "linked_nodes": [{ "node_id": "...", "link_nonce": "..." }]
}
```
Response checks `accepted_device_commands` and `rejected_ids`. Inbound `client.invoke` / `node.invoke` delivers `{ invoke_id, command_id, params_json }`.

---

## 5. `WKWebView` ↔ Native Swift Bridge (`window.webkit.messageHandlers`)

`index.html` uses `__HATCH_EMBED__` and `__endoBoot`, plus `window.webkit.messageHandlers.*`:
- `endoHatch` (primary lifecycle + `provideVestaAuth`, `provideRecoverySecret`, `provideCvmDerivedKey`, `{ action: "ready", ... }`)
- `endoBoot`, `endoLoginAppearance`, `endoLoginSession`, `endoAccountLanding`, `endoAccountLandingAppearance`, `endoAccountLogout`, `endoActivationPage`
- `endoRupload` (native media upload returning `{ mediaId }`)
- `endoDataExport` (native file export returning `{ ok, cancelled }`)
- `endoFilePickerAccept`, `endoGeolocation`, `endoGeolocationResult`, `endoWebAppearance`, `endoAppearance`, `endoLegacyScrollbars`, `endoScrollbars`, `endoSpacesConsole`, `endoProbeFinish`

**Windows Implication:** In WebView2, injecting a small shim that exposes `window.webkit.messageHandlers.*` forwarding via `window.chrome.webview.postMessage(...)` (or handling OAuth/file uploads natively in C#) lets us either host `https://muse.ai/?source=desktop_app` cleanly OR even leverage parts of the bundled frontend!

---

## 6. Official Mac `commands_v2` Inventory (Windows Porting Target)

All descriptions extracted from `MacOS/Muse` (offsets `63612000`–`63675000`):

### 6.1 Filesystem (`permission.files.*`, rejects credentials like `~/.ssh`, `~/.gnupg`, `~/.aws`, Trash)
- `files.list`: List folder (`path`, `sort`, `limit`, `offset`; default 20 entries, largest first).
- `files.search`: Recursive search (`path`, `recursive` default true; bounded to 100k entries / 1k matches / 6s).
- `files.read`: Paged UTF-8 text (`next_offset`, default 2000 lines) OR returns image for PNG/JPEG/GIF/WebP up to 3 MB.
- `files.upload`: Copy complete regular local file up to 50 MB to connected VM → returns `uploaded_path` (`uploads/...`).
- `files.write`: Create/overwrite local file from either `content` (UTF-8) OR `vm_path` (byte-for-byte copy up to 50 MB from VM).
- `files.edit`: Exact single-match `old_text` → `new_text` replacement (refuses binary & multi-match).
- `files.mkdir`: Create folder (`create_intermediates` default false).
- `files.rename`: Move/rename (fails if destination exists).
- `files.copy`: Byte-for-byte copy (refuses >2 GiB or >50k items).
- `files.trash`: Move to Recycle Bin / Trash (returns `trashed_path`, `failed_count`, `permission_denied_paths`).
- `files.get_tags` / `files.update_tags`: File tags (Windows: NTFS alternate stream or no-op/tag adapter).
- `files.subscribe`: File watch subscription (`fsEventsWatch`).

### 6.2 System & Local Server (`permission.system.*`)
- `environment.describe`: Machine OS/hardware/env summary (`refresh`).
- `system.run` / `system.run_shell`: Execute program or shell command (subject to `[LocalConnectorHITL]` approval & `permission.system.run*`).
- `system.privilege`: Privilege check/elevation query.
- `system.serve` / `system.serve_open` / `system.serve_stop`: Start/open/stop local HTTP preview server (`http://127.0.0.1:<port>`).

### 6.3 Computer Use (`permission.computer.*`)
- `screen.snap`: One-off screen observation without an active session.
- `computer.session`: Acquire/manage interactive desktop control session.
- `computer.observe`: Observe selected app/window (returns screenshot and/or numbered UI elements `observation_tree`).
- `computer.control`: Dispatch mouse/keyboard/window control (`open_app`, `activate`, `list_windows`, input actions). Enforces safety pause if an earlier action's state change cannot be confirmed until the user sends a new message from the desktop.

### 6.4 Browser & PIM (`permission.browser.*`, optional Windows adapters)
- `browser.task`, `browser.proxy`, `browser.endpoint.v1`, `https://muse.ai/browser/hbi/` (`[BrowserNode]` Chromium CDP / WebView2 bridge on `http://127.0.0.1:<port>`).
- `calendar.*`, `contacts.*`, `notes.*`, `reminders.*` (Windows can implement optional adapters or omit/mark unsupported in `commands_v2` inventory).
- `ui.navigate.*` & `ui.set.*` (controls frontend navigation & voice/appearance state).

---

## 7. Permission & HITL Policy Model (`[LocalConnectorHITL]`)

Binary strings show Mac's permission engine uses:
- Policy levels: `alwaysAllow`, `alwaysDeny`, prompt (HITL), and per-path / per-program scopes (`permission.system.run.program.*`, `permission.system.run.read`, `permission.system.run.write`, `permission.computer.control.app.*`, `permission.files.*`).
- Sentinel egress APIs on Noise gateway: `/permissions`, `/permissions/settings`, `/permissions/hitl`, `/permissions/scopes/{scope_type}/{scope_id}`, `/api/nodes/device-approval`.
- Our existing `PermissionGate.cs` + `ApprovalDialog.cs` already mirrors this model on Windows and should be extended with per-command/per-program allow rules.

---

## 8. Track 4 Findings (Claude Code, 2026-12-04)

Sources: `MacOS/Muse` strings and `Resources/hatch/index.html` (method tables, `encryptBodyChunk`, native host adapters).

### 8.1 VM file transfer (`files.upload`, `files.write` + `vm_path`) — implemented in `VmFileTransfer.cs`
- **`files.upload`**: copies one complete regular local file, **≤ 50 MB**, to the VM with `POST /fs/upload` (daemon service), `multipart/form-data`, part `name="file"; filename="…"`. Returns `uploaded_path`, a unique `uploads/…` path relative to the VM home. `/fs/upload/status` also exists (unused).
- **`files.write`**: exactly one of `content` (UTF-8) or `vm_path`. Mac error strings: `files.write accepts either content or vm_path, not both`, `files.write requires content or vm_path`, `vm_path_not_file` (`… is not a regular file on the VM. vm_path must name one file. Nothing was written.`).
- **`vm_path` rule** (Mac string): one file relative to the VM home, e.g. `workspace/out/party.gif`, with no `..` segments, control characters or absolute path.
- **Read path**: `POST /fs/stat` (`{ "path": … }`) then `GET /fs/raw/{*path}` (web table: `responseType: binary`, `responseIdleTimeoutMs: 60000`, `channel: media`). Each segment is percent-encoded.
- **Framing for large bodies**: the web client sends `request { …, endBody: false }` followed by `bodyChunk { data, endBody }` frames on the same stream (`encryptBodyChunk`), and cancels with `reset { code: CANCELLED }` (`encryptReset`). Responses also arrive as `response` + `bodyChunk` frames. `HatchGatewayClient.RequestAsync` now does the same: bodies > 256 KB stream as 32 KB BodyChunks, responses have an idle timeout and a byte cap, and abandoned streams are reset.
- **`files.read`** on Mac redirects binaries and images over the 3 MB inline limit to `files.upload`; the Windows node now does the same.
- **Not verified live**: the exact `/fs/upload` and `/fs/stat` response JSON. `VmFileTransfer` accepts `uploaded_path`/`path`/nested `files[]` forms and `is_file`/`is_dir`/`type`/`size` stat fields; check against a real VM on the interactive desktop.

### 8.2 `browser.task.*` (Mac `BrowserNode`) — not implemented, blocked on protocol capture
- Device commands in the binary: `browser.task.register`, `.create_target`, `.capture_target`, `.control`, `.retire`, `.state`, `.inventory`, `.list_targets`, plus policy commands `.policy`, `.enhanced_policy`, `.header_policy`, `.site_access`, `.blocked_policy` (described as "JSON `…` params in, JSON receipt out"). These are machine-to-machine commands driven by the VM's browser-task service, not tools the model calls directly.
- Mac launches its own Chromium with `--remote-debugging-address=127.0.0.1 --remote-debugging-port=0` and drives it over CDP (`Target.createTarget`, `Page.captureScreenshot`, `DOM.getNodeForLocation`, click hit-test re-verification, screen streaming). It enforces a server blocklist (`/hatch/browser/blocklist/check`, `/hatch/browser/blocklist/filter`) and per-instance policies, and logs `[BrowserNode] not advertised installed=` when its Chromium is missing — i.e. a Mac without the browser node simply does not advertise `browser.task.*`, and browser tasks run on the cloud browser (`browser.lease`).
- The JSON parameter and receipt schemas are not recoverable from strings. Implementing the adapter needs a decrypted capture of real `browser.task.*` invocations from a Mac running Muse 15.0 with the browser node enabled, and the blocklist/policy checks must be ported with it. Until then the Windows node does not advertise `browser.task.*` (same state as a Mac without Chromium).
- The web-side `browser_task.*` methods (`/api/browser-task/{task_id}/…`: lease, takeover, present, viewer, heartbeat, close, release, stop, clipboard) are VM-side task APIs for the UI, unrelated to the device commands.

### 8.3 `window.webkit.messageHandlers.endo*` — no shim needed for hosting `https://muse.ai`
- Native bridge calls use WKScriptMessageHandlerWithReply semantics: `postMessage(body)` returns a Promise of the native reply (e.g. `endoRupload` → `{ mediaId }`, `endoDataExport` → `{ ok, cancelled }`).
- `endoDataExport` streams an export as `{action:"begin",id}`, `{action:"write",id,dataBase64}`, `{action:"complete",id,filename}` (→ `cancelled` aborts), `{action:"discard",id}`.
- In the Mac-embedded bundle these adapters are registered unconditionally at startup by the native-host bootstrap, together with providers for the gateway URL / VM auth token and account session (`__HATCH_EMBED__`). Without a native export sink the same code falls back to the browser path (OPFS `navigator.storage.getDirectory` + download), which WebView2 supports.
- Exposing `endoHatch` makes the page report `interface: desktop_app` and run native-host flows over it: the confidential-VM activation and PIN-change pages install `window.endoHatch = { provideVestaAuth, provideRecoverySecret, provideCvmDerivedKey, … }`, post `{action:"ready"}`, and wait for the native app to call those functions back with auth and CVM key material that a Windows shim has no way to produce.
- `endoGeolocation`, `endoFilePickerAccept`, `endoWebAppearance` appear only in scripts the Mac app injects to patch WKWebView gaps (CoreLocation bridge, NSOpenPanel `accept` filters, theming). WebView2 (Chromium) already provides the native file dialog with `accept` filters, `navigator.geolocation` via its permission prompt, uploads and downloads.
- Conclusion: when hosting remote `https://muse.ai`, a shim would be dead code at best and could switch the page into native-embed mode at worst. A shim only matters if the Mac-embedded bundle itself is hosted, which would require emulating the whole native host.

### 8.4 Tags, serve, privilege (Track 5)
- Mac strings: `files.get_tags` — "Read the Finder tag names on a Mac file or folder. To change them, use files.update_tags."; `files.update_tags` — "Add or remove Finder tags … Pass add, remove or both; names are case-sensitive and may not appear in both. Returns the tags read back after saving."; the `files.search` tag filter is "Exact Finder tag name, case-insensitive." Windows mirrors these rules with an NTFS stream (`:Muse.Tags`) because Windows has no Finder tags.
- `system.serve` has an off-switch on Mac ("system.serve is turned off in Muse on this Mac, so nothing is being served. Don't retry…"); its parameter schema is not in the strings, so the Windows catalog describes its own (`path`, `port`; `serve_id`, `path` for `serve_open`; `serve_id` for `serve_stop`). These commands are model-facing (the description is the contract), unlike the machine-driven `browser.task.*`.
- `system.privilege` on Mac relates to administrator authorization ("Note that this will require an administrator password."). The Windows version only reports elevation state and never elevates.
- Mac `computer.observe` / `computer.control` receipts carry `observation_id`, numbered elements (`observation_tree`) from Accessibility or OCR, and actions such as `click_element` (by label or element number), `menu`, `type` with `element_number`, plus a safety pause when an action's effect cannot be confirmed. Windows still exposes screenshots + normalized coordinates (WinCUA); UI Automation element numbering is the next parity step.

---

## 9. Track 8 Spec: `/chat/stream`, `/chat/history`, & `/api/nodes/list` (from `index.html`)

- **`chat.stream`**: `POST /chat/stream` (`noiseOnly: true`, `streamMode: "subscription"`).
  - Request body observed in `index.html` (`sendGatewayCommand` @ `21746542` & chat composer @ `18653819`):
    ```json
    {
      "items": [{ "type": "text", "text": "<prompt>" }],
      "node_id": "<target-node-id>",
      "session_id": "<optional-session-id>"
    }
    ```
  - Streamed event families observed in `index.html` (@ `10636378`–`10636650`):
    - `delta.text_*`, `delta.message_*`, `message.*` (assistant text / message updates)
    - `delta.tool_*` (tool calls & outputs)
    - `tasks.*`, `scheduler.*`, `task.status` (task lifecycle)
    - `feed.*`, `activity.*`
- **`chat.stream_events`**: `POST /chat/stream-events` (`noiseOnly: true`, `streamMode: "subscription"`), accepts `{ message_id | reply_to_message_id, stream_lane: "all", limit }`.
- **`chat.history`**: `GET /chat/history` (`maxResponseBytes` bounded, `shrinksLimitOnByteLimit: true`).
- **`node.list`**: `POST /api/nodes/list` (alias `/nodes/list`) — returns paired device nodes (including official Chrome/Edge browser extension nodes if connected).
