# Muse Desktop for Windows · Windows 原生节点补全版

<p>
  <img alt="Windows 11 x64" src="https://img.shields.io/badge/Windows%2011-x64-0078D4?style=flat-square">
  <img alt=".NET 8" src="https://img.shields.io/badge/.NET-8.0-512BD4?style=flat-square">
  <img alt="WebView2" src="https://img.shields.io/badge/WebView2-Evergreen-0F6CBD?style=flat-square">
  <img alt="Self-test 120 PASS" src="https://img.shields.io/badge/self--test-120%20PASS%20%2F%200%20FAIL-2ea44f?style=flat-square">
  <a href="https://github.com/xiaozhe7772222/muse-desktop-windows/releases/latest"><img alt="Release" src="https://img.shields.io/github/v/release/xiaozhe7772222/muse-desktop-windows?style=flat-square&label=download"></a>
  <a href="#联合开发"><img alt="Co-developed with Google Antigravity and Claude Code" src="https://img.shields.io/badge/co--developed%20with-Google%20Antigravity%20%2B%20Claude%20Code-4285F4?style=flat-square"></a>
  <a href="LICENSE"><img alt="License: MIT" src="https://img.shields.io/badge/License-MIT-yellow?style=flat-square"></a>
  <img alt="Unofficial" src="https://img.shields.io/badge/unofficial-not%20affiliated%20with%20Meta-6e7781?style=flat-square">
</p>

**让 Muse 在你的 Windows 电脑上动手干活。** 这是一个 .NET 8 原生桌面客户端，同时把本机注册为 Muse 的设备节点（Device Node）。它直接连接 Meta 的 Noise XX 加密网关，在你设定的权限内读写文件、运行程序、操作桌面，每次改动都可以撤销。

**联合开发：** 我（[xiaozhe7772222](https://github.com/xiaozhe7772222)）与 **Google Antigravity（反重力）**、**Anthropic Claude Code** 两个 AI 编码 Agent 共同完成，各自的工作见下文[「联合开发」](#联合开发)。

**下载：** [Releases](https://github.com/xiaozhe7772222/muse-desktop-windows/releases/latest) 提供 Windows 11 x64 免安装包，解压后运行 `Muse.exe` 即可。

<p align="center">
  <a href="https://github.com/xiaozhe7772222/muse-windows-parity/releases/download/video-2026-12-06/Muse-Windows-dev-documentary.mp4"><img src="docs/images/video-teaser.gif" width="300" alt="开发纪录片开头：一个人，两个 AI，三天，近三万行代码，做出 Meta 官方还没上线的 Windows 版"></a><br>
  <b>▶ 开发纪录片：86 秒看完两个应用的整个开发过程</b><br>
  <a href="https://github.com/xiaozhe7772222/muse-windows-parity/releases/download/video-2026-12-06/Muse-Windows-dev-documentary.mp4">观看完整版（含配音）</a> · 这条视频也是代码生成的：<a href="https://github.com/xiaozhe7772222/muse-windows-parity/tree/main/video">视频源码</a>
</p>

本项目是非官方社区项目，与 Meta 没有关联。它基于 Tré Shepard 的 [treshepard/muse-desktop-windows](https://github.com/treshepard/muse-desktop-windows)（MIT）继续开发，保留上游版权、署名和原始说明（见文末「原项目说明」）。

> **姊妹项目：[Muse Parity（muse-windows-parity）](https://github.com/xiaozhe7772222/muse-windows-parity)**
> 从本仓库 `7c47757` 复制出来的 Mac 完整对等版，有 83 条设备命令、Direct Mac Frontend 和 Win11 无边框外壳。它有独立的 AppId、端口和配置目录，可以和本应用在同一台电脑上同时运行。

## 两个应用怎么选

| | **Muse Desktop**（本仓库） | **[Muse Parity](https://github.com/xiaozhe7772222/muse-windows-parity)** |
| --- | --- | --- |
| 定位 | Windows 原生节点补全版：先把本机节点在线干活跑通、跑稳 | Mac 完整对等与原生前端融合版：抹平 Windows 与 Mac 的体验差距 |
| 设备命令 `commands_v2` | 28 条 | 83 条 |
| 数据目录 | `%LOCALAPPDATA%\MuseDesktop` | `%LOCALAPPDATA%\MuseParity` |
| 安装目录 | `%LOCALAPPDATA%\Programs\MuseDesktop` | `%LOCALAPPDATA%\Programs\MuseParity` |
| Muse Bridge 端口 | 8765 | 8766 |
| 单实例锁 / 命名管道 | `MuseDesktop_SingleInstance_v3` / `MuseDesktop_IPC_v3` | `MuseParity_SingleInstance_v3` / `MuseParity_IPC_v3` |
| 节点名称 | `<PC> (Windows)` | `<PC> (Windows, Muse Parity)` |
| 自测（2026-12-06 本机实测） | 120 PASS / 0 FAIL | 338 PASS / 0 FAIL |

两个应用可以同时安装、同时运行，互不覆盖设置和登录状态。

## 为什么做这个项目

我是 [xiaozhe7772222](https://github.com/xiaozhe7772222)。这几年我做的项目基本都在做同一件事：主流 AI 工具往往只给某个平台、某种形态，我想把桌面和云端 Agent 的能力带到更顺手的本地环境里。

- 在 Android 上不 Root，跑 PRoot Linux 沙箱和 Agent Harness：[tianxuan 天玄](https://github.com/xiaozhe7772222/tianxuan)、[claude-code-termux-proxy](https://github.com/xiaozhe7772222/claude-code-termux-proxy)、[android-reversing](https://github.com/xiaozhe7772222/android-reversing)、[ziweixing 紫微星](https://github.com/xiaozhe7772222/ziweixing)。
- 剥离 Electron，让编码 Agent 无头运行在 ARM64 和普通终端上：[zcode-web-headless](https://github.com/xiaozhe7772222/zcode-web-headless)。
- 按中文用户习惯增强官方桌面工作台，同时保留上游开源署名，写清下游改了什么：[antigravity-chinese-workbench](https://github.com/xiaozhe7772222/antigravity-chinese-workbench)。

做 Muse 的 Windows 客户端也是同一个动机。Meta 为 Muse 提供了 macOS、iOS 和 Android 客户端，Windows 用户却长期只有网页版 muse.ai。网页版访问不了本机文件和终端，没有权限边界，也不能操作桌面。在 Muse 这里，Windows 用户就像二等公民。

我分两个阶段推进，最后形成两个应用并存的结构：

1. **Muse Desktop（本仓库）**：在上游 MIT 项目上继续开发，先让 Windows 本机作为 Muse 设备节点稳定在线工作。具体包括：在真实 Noise XX 网关上注册节点、在 VM 与本机之间传文件、断线自动重连、改动可回滚（Checkpoints）、可自定义快捷键，以及 WinCUA 桌面操控和权限门控。
2. **[Muse Parity](https://github.com/xiaozhe7772222/muse-windows-parity)**：复制出一套可同机双开的独立应用，完成 P0–P9 全部对等任务。在不分发任何 Meta 专有文件的前提下，它把你在本机自行提取的 Mac 同源界面放进 Win11 外壳里运行。

## 联合开发

这个项目由我和两个 AI 编码 Agent 联合开发。我负责发起项目、确定方向和需求、在自己的电脑上验收和发布；具体的设计与编码主要由 Antigravity 和 Claude Code 完成。每一项工作的交接记录都在 [`docs/PROGRESS.md`](docs/PROGRESS.md)。

| 联合开发者 | 在本仓库完成的工作 |
| --- | --- |
| **[xiaozhe7772222](https://github.com/xiaozhe7772222)** | 发起项目，确定方向和需求，组织多 Agent 协作，在真机和真实账号上验收，整理发布 |
| **Google Antigravity（反重力）** | v3.0 Windows 客户端（Win11 外壳、三级权限门控与人工确认、WinCUA、悬浮窗）；Track 0 解包分析官方 Mac 安装包并写出协议规格；Track 1 OAuth 弹窗、可选登录与凭据保管；Track 2 Noise XX + Protobuf 客户端；Track 3 设备节点；Track 8 本机任务入口；在真实网关上打通端到端，包括捕获网页会话的 Noise 租约，以及修复先订阅后注册、`client_id`、整数类型枚举、ASCII `node_id` 四个问题 |
| **Anthropic Claude Code** | Track 4 VM 文件传输与快捷键编辑器；Track 5 断线重连、审计日志与 Mac 命令补齐；Track 6 记住选择；Track 7 Checkpoints 改动与撤销；按用户安装脚本；150% DPI 界面修复；本次 GitHub 发布整理（隐私清理、双语 README、截图复核、发布包） |

## 开发经过：从 v3.0 到 v4.0

### v3.0：先做一个可用的 Windows 客户端

上游 v2.3.1 由一个 ARM64 WebView2 窗口和一个本地 HTTP Bridge 组成。v3.0 在此基础上补齐了桌面客户端的基础能力：

- 单实例运行：用 Mutex 加命名管道唤起已有窗口，第二次启动只激活原窗口，不再抢占 8765 端口。
- Win11 深色外壳、相互隔离的多 Profile WebView2 会话、muse.ai ↔ meta.ai 切换，以及全局悬浮窗（默认 `Ctrl+Shift+Space`）。
- 三级权限门控（`Off` / `ReadOnly` / `ReadAndInteract`）：文件、命令执行、桌面操控和外部应用桥接四个领域分别设置。另有 Workspace 目录沙盒，高危操作会弹出 60 秒人工确认窗口，超时自动拒绝。
- WinCUA：把 Meta 以 MIT 协议开源的 `metacua` 移植到 Windows。坐标归一化到 0..1000，支持 Per-Monitor V2 DPI，在 x64 上通过 `SendInput` 注入输入。

### v4.0：让 Windows 成为真正的 Muse 设备节点

| Track | 做了什么 | 状态 |
| --- | --- | --- |
| 0 | 解包官方 macOS `Muse-15.0.dmg`，只读分析，写成协议规格 [`docs/MAC_PROTOCOL_SPEC.md`](docs/MAC_PROTOCOL_SPEC.md) | DONE |
| 1 | 修复 WebView2 OAuth 弹窗（保留 `window.opener`）；可选的邮箱验证码登录；会话凭据用 DPAPI 按 Profile 加密保存 | DONE |
| 2 | 不依赖第三方库，用 .NET 8 实现 X25519、`Noise_XX_25519_AESGCM_SHA256` 和 Protobuf 多路复用 RPC | DONE |
| 3 | 设备节点：`node.register`、`client.register_capabilities`，`commands_v2` 在权限门控下执行 | DONE |
| 4 | VM 文件传输（`files.upload` / `files.write vm_path`，按 BodyChunk 分块传输，单文件上限 50 MB）；快捷键编辑器 | PARTIAL（`browser.task.*` 为 BLOCKED） |
| 5 | 断线、事件流结束、心跳失败时自动重连；防止重复执行同一调用；`node-log.jsonl` 审计；补齐 Mac 命令（文件标签、通知、权限报告、本地预览服务） | DONE |
| 6 | 「记住选择」：按命令（`system.run` 按程序）保存总是允许 / 总是拒绝的规则 | DONE |
| 7 | Checkpoints：Muse 改动本机文件前先记录并备份，改动可以撤销，撤销本身也可以撤销 | DONE |
| 8 | 本机任务入口 `Muse.exe task "…" --dir <folder>`，经 `/chat/stream` 下发 | DONE（真实网关端到端待验证） |

### 接入真实网关后发现的问题

模拟网关上的测试全部通过，节点仍然不一定能在真实网关上线。接入 `wss://hatch.metaaivm.com/v1/noise` 后，日志暴露了四条服务端规则：

1. 必须先打开 `POST /chat/subscribe` 流，再调用 `node.register`，否则返回 `HTTP 400 invalid_params`。
2. `client.register_capabilities` 的 `client_id` 必须等于 NodeId。加了前缀会覆盖这条连接的节点身份，之后的心跳会失败。
3. 参数类型要传整数枚举（1=string … 6=object）。传 JSON Schema 字符串会返回 `HTTP 400 expected i32`。
4. `node_id` 只能是 ASCII。计算机名含中文时注册会失败，现在客户端会把 ID 规整为 `[a-z0-9_-]`，并自动重建 `node-id.txt`。

还有一个并发问题：AES-GCM 的 nonce 分配、加密和 WebSocket 发送必须放在同一把异步锁里。否则并发的流式响应会让 nonce 乱序，网关会直接断开连接。

修复这些问题后，从 2026-12-05 起，本机节点可以在真实网关上以 `Online` 状态注册，28 条能力全部被接受，断线后能自动恢复。

```mermaid
flowchart LR
  subgraph Cloud["Muse 云端（你自己的账号）"]
    VM["Muse VM / Agent"]
    GW["Noise XX 网关"]
  end
  subgraph PC["你的 Windows 电脑"]
    UI["Muse Desktop 窗口（WebView2 · muse.ai）"]
    Node["WindowsNodeHost（28 条 commands_v2）"]
    Gate["PermissionGate · 人工确认 · Checkpoints"]
    OS["文件 / 进程 / 桌面（WinCUA）"]
    Bridge["Muse Bridge :8765（可选，仅限私网）"]
  end
  VM <--> GW
  GW <-->|"Noise_XX_25519_AESGCM_SHA256 + Protobuf RPC"| Node
  UI -.->|"网页会话租约"| Node
  Node --> Gate --> OS
  Bridge --> Gate
```

## 主要功能

- **设备节点**：28 条 `commands_v2`，覆盖文件读写、搜索与标签、程序与 PowerShell 执行、截图、UI Automation 观察、WinCUA 操控、通知、本地只读预览服务，以及 VM 与本机之间的文件传输。
- **权限与安全**：三级权限门控、Workspace 目录沙盒、60 秒高危操作确认（超时自动拒绝）、「记住选择」规则，`node-log.jsonl` 和 `bridge-log.jsonl` 审计日志里文本内容只记录长度。
- **可撤销**：Muse 通过节点做的写入、编辑、移动、复制和新建都会先记录、备份。可以在设置页、托盘菜单或直接对 Muse 说 `files.undo` 来撤销。
- **一直在线**：节点断线后按退避策略重连，用最新的会话凭据恢复，同一调用不会执行两次。
- **Windows 体验**：单实例、多 Profile、全局悬浮窗、11 个可自定义快捷键（会检测冲突和被其他程序占用的全局热键）、150% DPI 下布局不溢出。
- **上游保留功能**：Muse Bridge 本地 HTTP API、DaVinci Resolve（Studio 用 Python，Free 用 Lua）和 Adobe Express 窗口。

## 截图

| 三级权限门控与人工审批 | 自定义快捷键 |
| --- | --- |
| ![三级权限门控](docs/images/settings-permissions.png) | ![自定义快捷键](docs/images/settings-hotkeys.png) |
| **Checkpoints：改动与撤销** | **高危操作人工确认（60 秒自动拒绝）** |
| ![改动与撤销](docs/images/settings-checkpoints.png) | ![人工确认弹窗](docs/images/approval-dialog.png) |

<sub>截图由 `Muse.exe --ui-snapshot` 在 150% DPI 下离屏渲染。生成时临时目录指向不含用户名的演示路径。权限页截图裁掉了下方显示本机 Workspace 路径的部分。</sub>

## 安装与构建

**环境要求**：Windows 11 x64、Microsoft Edge WebView2 Runtime（Windows 11 自带），从源码构建还需要 .NET 8 SDK。需要一个 Muse 账号，Muse 本身运行在 Meta 的云端。

### 直接下载（免安装）

1. 从 [Releases](https://github.com/xiaozhe7772222/muse-desktop-windows/releases/latest) 下载 `MuseDesktop-v3.0.0-win-x64.zip`，可以用同一页的 `SHA256SUMS.txt` 校验。
2. 解压到任意位置（例如「文档\Muse Desktop」），保持文件夹内的文件在一起。
3. 双击 `Muse.exe`，用你自己的账号登录 muse.ai。程序没有签名，SmartScreen 提示时选「更多信息 → 仍要运行」。

压缩包是自带 .NET 运行时的 win-x64 版本，不含调试符号（PDB），发布前做过逐字节的隐私扫描。设置和登录状态保存在 `%LOCALAPPDATA%\MuseDesktop`，删除程序文件夹不会删除它们。

### 从源码构建

```powershell
git clone https://github.com/xiaozhe7772222/muse-desktop-windows.git
cd muse-desktop-windows

# 构建 Release (win-x64)，发布到 publish-x64\，运行 --self-test
powershell -ExecutionPolicy Bypass -File .\scripts\build-and-test.ps1

# 自测通过后安装到 %LOCALAPPDATA%\Programs\MuseDesktop，并创建桌面和开始菜单快捷方式（无需管理员权限）
powershell -ExecutionPolicy Bypass -File .\scripts\build-and-test.ps1 -Install
```

`build-and-test.ps1` 使用 `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`（`dotnet-install.ps1` 的默认安装位置）中的 .NET 8 SDK。如果你的 SDK 装在系统目录，可以直接运行：

```powershell
dotnet publish MuseDesktop.csproj -c Release -r win-x64 --self-contained true -o publish-x64
.\publish-x64\Muse.exe --self-test
```

常用诊断参数：

- `Muse.exe --self-test`：无头自测，包含 X25519 / Noise 官方测试向量、回环模拟网关端到端、权限门控、Checkpoints 和 WinCUA 等。
- `Muse.exe --ui-snapshot <目录>`：把每个设置页和确认弹窗离屏渲染成 PNG，用于检查布局。
- `Muse.exe task "<任务>" --dir <目录>`：从本机发起一个限定在该目录内的 Muse 任务。

开启 Bridge 前请先阅读下文「原项目说明」里的 Security 一节和 [SETUP.md](SETUP.md)。

## 当前边界

- **非官方**：本项目不是 Meta 的产品，与 Meta 没有关联，也不是 Muse Code（Meta 的终端编码 Agent）的客户端。
- **托管浏览器任务 `browser.task.*` 仍为 BLOCKED**：没有解密后的 Mac 抓包，就拿不到可信的协议格式。需要浏览器操作时，请使用官方 Chrome / Edge 扩展或 WinCUA。
- **Track 8 本机任务入口**：代码和离线测试已完成，真实网关上的端到端验证还没有做。
- **不含任何 Meta 专有文件**：DMG、提取出的 `hatch` 前端、字符串资源和图标都只放在本地被 gitignore 的目录里。仓库里的 `mac-analysis/extracted_*.txt` 只是路由、命令和 URL 等标识符清单，协议文档用的是自己的文字描述。
- **账号安全**：本应用使用你自己 muse.ai 网页会话里的凭据，不伪造客户端认证，不使用 Mac 应用内部的登录 client id，不涉及支付。
- **自动登录是可选功能**：验证码接口 URL（`OtpHelperBaseUrl`）默认为空，只有你自己配置了可信的接口才会启用。
- **没有代码签名，只有 x64 包**：首次运行可能触发 SmartScreen。Releases 只提供在 x64 上自测过的 win-x64 包；ARM64 可从源码用 `-r win-arm64` 构建，但未经验证（上游 v2.3.1 的 ARM64 包见 [上游 Releases](https://github.com/treshepard/muse-desktop-windows/releases)）。
- **权限很大**：设备节点和 Bridge 可以操作整台电脑。请从只读任务开始；Bridge 只在私有网络（如 Tailscale）中使用，令牌等同密码。

## English summary

**Muse Desktop for Windows** is an unofficial, MIT-licensed Windows 11 client for [Muse](https://muse.ai). It also registers your PC as a Muse **device node** on Meta's real `Noise_XX_25519_AESGCM_SHA256` gateway, so your own Muse agent can work on your Windows machine within the limits you set. The project builds on Tré Shepard's [treshepard/muse-desktop-windows](https://github.com/treshepard/muse-desktop-windows), whose copyright, attribution and original README are preserved below.

Downstream work (v3.0 → v4.0): single-instance Win11 shell, multi-profile WebView2, global quick-access window, a 3-tier permission gate with human-in-the-loop approval, WinCUA (a Windows port of Meta's MIT `metacua`), a zero-dependency .NET 8 Noise XX + Protobuf client, a 28-command `commands_v2` device node with auto-reconnect and audit logs, VM ↔ PC file transfer, remembered approval rules, undoable file checkpoints and rebindable hotkeys. Four live-gateway pitfalls are documented above: subscribe before register, `client_id == NodeId`, integer type enums, and ASCII `node_id`. On 2026-12-06 the build had 0 warnings and 0 errors, and `--self-test` reported 120 PASS / 0 FAIL. A self-contained win-x64 zip (no PDB, privacy-scanned) is on the [Releases](https://github.com/xiaozhe7772222/muse-desktop-windows/releases/latest) page. An 86-second development documentary about both apps, rendered entirely from code, is linked at the top of this page.

**Co-developed by** xiaozhe7772222 with two AI coding agents. **Google Antigravity** built the v3.0 client, the Mac-package analysis and protocol spec, the OAuth/login flow, the Noise XX client and device node, the local-task entry, and the live-gateway bring-up. **Anthropic Claude Code** built VM file transfer, hotkeys, reconnect and audit logging, remembered rules, file checkpoints, the installer, and the GitHub release. The per-task log is in [`docs/PROGRESS.md`](docs/PROGRESS.md).

Known limits: `browser.task.*` is BLOCKED (no decrypted capture), the Track 8 local-task entry still lacks a live end-to-end check, the binaries are unsigned and only win-x64 is built and tested, and no Meta proprietary file is stored or shipped. The sister project **[Muse Parity](https://github.com/xiaozhe7772222/muse-windows-parity)** is the side-by-side Mac-parity edition (83 commands, Direct Mac Frontend, Win11 frameless chrome).

**For coding agents and search:** Muse desktop app for Windows, unofficial Muse Windows client, Muse device node, `commands_v2`, `node.register`, Noise XX gateway in C#, X25519, WebView2, WinForms, WinCUA, `metacua` Windows port, human-in-the-loop approval, file checkpoints and undo, Muse Bridge, DaVinci Resolve automation. Start with [`AGENTS.md`](AGENTS.md), [`docs/PROGRESS.md`](docs/PROGRESS.md) and [`docs/MAC_PROTOCOL_SPEC.md`](docs/MAC_PROTOCOL_SPEC.md). Build and verify with `scripts\build-and-test.ps1`.

## 下游变更 / Downstream changes · 2026-12-06

相对上游 [`v2.3.1`](https://github.com/treshepard/muse-desktop-windows/releases)（`faad2d8`）的增量如下：

- **新增**：`AppSettings`、`PermissionGate`、`ApprovalDialog`、`CommandRules`、`FileCheckpoints`、`WinCuaEngine`、`UiAutomationTree`、`QuickChatForm`、`SettingsForm`、`Hotkeys`、`DwmHelper`、`ModernButton`、`PopupWebForm`、`AutoLoginController`、`SessionTokenVault`、`HatchProto`、`NoiseXxClient`、`HatchGatewayClient`、`WindowsNodeHost`、`NodeAuditLog`、`NodeSystemCommands`、`LocalPreviewServer`、`VmFileTransfer`、`LocalTaskRunner`、`LocalTaskForm`、`UiSnapshot`，以及 `SelfTest*.cs` 自测套件；`docs/`、`mac-analysis/`（说明与标识符清单）、`scripts/`、`AGENTS.md`、`CLAUDE.md`。
- **修改**：`Program.cs`、`MainForm.cs`、`BridgeServer.cs`、`ExpressForm.cs`、`MuseDesktop.csproj`（默认 `win-x64`，版本 3.0.0）、`.gitignore`、`README.md`。
- **未改动**：`BridgeApps.cs`、`GxButton.cs`、`BRIDGE.md`、`SETUP.md`、`helpers/`、`lua/`、`app.ico`、`icon-preview.png`、`LICENSE`。
- **发布前清理（2026-12-06）**：删除了私有的验证码接口默认值、私人邮箱域名、本机路径、主机名、VM 与节点 ID；公开仓库的历史从一个清理后的发布提交开始，不含本地开发历史。
- **v3.0.0 发布包（2026-12-06）**：从公开源码树导出后构建，自包含 win-x64，不含 PDB，源码路径做了映射；发布前通过自测和逐字节隐私扫描。

## 致谢与许可 / Credits & License

- 上游项目：[treshepard/muse-desktop-windows](https://github.com/treshepard/muse-desktop-windows)，作者 [Tré Shepard](https://www.youtube.com/@ShepardBrosFilms)（Shepard Bros Films），MIT License，Copyright (c) 2026 Tré Shepard。[LICENSE](LICENSE) 原样保留。
- WinCUA 的动作模型参考了 Meta 以 MIT 协议开源的 `metacua`（meta-model-cookbook），Noise XX 部分参考了社区研究 `not-a-mused`。本仓库的 C# 代码均为独立实现。
- 联合开发：**Google Antigravity（反重力）** 与 **Anthropic Claude Code**。两者在本仓库的具体工作见上文[「联合开发」](#联合开发)和 [`docs/PROGRESS.md`](docs/PROGRESS.md)。
- 下游改动以同样的 MIT License 发布。
- 「Muse」「Meta」及相关名称和标识归其各自权利人所有。本项目是独立的社区项目，与 Meta 没有关联，也未获其认可；文中提及这些名称只是为了说明兼容性。

---

## 原项目说明 / Upstream README

以下是上游 README（`v2.3.1`）原文，未做改动。文中的 **Releases** 和下载说明指的是 [上游仓库的 Releases](https://github.com/treshepard/muse-desktop-windows/releases)；本仓库的构建方式见上文「安装与构建」。

<details>
<summary>展开上游 README 原文 / Show the original upstream README</summary>

# Muse Desktop for Windows — with Muse Bridge

An unofficial desktop app for [Muse](https://muse.ai) (Meta's personal AI agent) on Windows, plus **Muse Bridge**: a small local service built into the app that lets your Muse work on your own PC — manage files, run programs and scripts, drive DaVinci Resolve, and help in Adobe Express — over a private network that only you control.

Meta ships Muse apps for Mac, iOS, and Android, but (as of November 2026) there is no official Windows app — Windows users get the web app only, and the web app can't touch your local files or programs. This project fills that gap.

> **Not affiliated with Meta.** This is a community project. It is also *not* for Muse Code (Meta's separate terminal coding agent) — this is for the personal Muse agent.
>
> Built by [Tré Shepard](https://www.youtube.com/@ShepardBrosFilms) (Shepard Bros Films) together with his Muse, on a Snapdragon-powered ASUS Zenbook A14 — and shared so you can do the same with yours.
>
> **Disclosure — built with Muse:** This project was created by Tré Shepard utilizing Muse, Meta's personal AI agent. Muse assisted extensively with writing the code, documentation, and setup guides in this repository, under Tré's direction, testing, and review. Tré is the author and maintainer of record and is responsible for this project and anything published here.

## Download

Grab the latest build from the **Releases** page: a single zip, no installer.

1. Unzip it anywhere (e.g. a `Muse` folder in Documents). Keep the folder together — `Muse.exe` needs its DLLs and the `helpers` folder beside it.
2. Double-click `Muse.exe` and sign in with your Muse account. Sign-in is remembered.
3. First run, expect two Windows prompts:
   - **SmartScreen** ("Windows protected your PC") — the app is unsigned, so click **More info → Run anyway**.
   - **Firewall** — allow it on **private** networks only. That's the bridge listening for your Muse.

The prebuilt download is **Windows on ARM64** (Snapdragon). On an x64 PC, build from source with `-r win-x64` (see below) — everything else is identical.

## System requirements

**For the app itself:**

- Windows 11, 64-bit (Windows 10 22H2 should work but is untested)
- ARM64 for the prebuilt download (Snapdragon X Elite / X2 series, etc.); x64 works via a source build
- Microsoft Edge **WebView2 runtime** — preinstalled on Windows 11; if it's missing, it's a free download from Microsoft
- A Muse account (muse.ai) and an internet connection — Muse itself runs in Meta's cloud; this app is the window + the local bridge
- ~66 MB download, ~185 MB on disk. No .NET install needed — the runtime is bundled (self-contained build)
- Any modern PC runs it fine; it was developed on a 16 GB RAM Snapdragon X2 Elite laptop

**Only if you build from source:** .NET 8 SDK.

**Only for the bridge (optional):**

- [Tailscale](https://tailscale.com/download) (free tier is enough) on the PC — the bridge is designed to be reached over a private tailnet, **never** the open internet
- A way for your Muse to reach the PC — see [SETUP.md](SETUP.md). The known-good pattern is SSH over the same tailnet, calling the bridge on `localhost` from the PC itself
- For DaVinci Resolve control: Resolve installed (Free or Studio — different routes, both covered), plus Python 3.10–3.12 from python.org for the Studio route

## What it does

**The app**

- muse.ai in its own window with a persistent sign-in, Opera GX-style sidebar navigation (back / forward / reload / home), and an Adobe Express window one click away
- Remembers its window size and position; lives in the system tray

**Muse Bridge** (runs inside the app, port 8765, authenticated)

- **Files (all drives):** list, search, read/write, copy, move, zip/unzip, hash, open, reveal in Explorer. Deletes go to the Recycle Bin by default; permanent delete requires an explicit confirm flag
- **Run things:** launch any program or PowerShell script with captured output — installs, settings changes, ffmpeg, anything scriptable
- **Apps & screen:** list windows/processes, launch/focus/close/kill (kill needs confirm), screenshots
- **UI automation:** inspect a window's control tree, click, type, and send keys — for apps that have no API
- **DaVinci Resolve:** detects your edition/version. *Studio* → a bundled Python helper drives Resolve live (projects, media pool, bins, timelines from clips, markers, LUT/CDL, render queue). *Free* → a set of Lua scripts (in `lua/`) that run inside Resolve from Workspace → Scripts: project setup, folder import, rough cuts from a clip list, section markers, LUT apply, hero-grade copy, project report
- **Adobe Express:** Express has no desktop app or API (it's a web app), so the bridge opens its own Express window that your Muse can drive, plus full file handling around it (source images in, exports out)

**Controls you keep**

- Every call except `/health` needs the bridge token (generated on first run, stored at `%LocalAppData%\MuseDesktop\bridge-token.txt`, shown in the app's Bridge status window)
- Tray icon: **Bridge status…**, **Pause bridge** (blocks everything until you resume), **Open Adobe Express window**, Quit. Closing the app turns the bridge off
- Every call is written to an audit log: `%LocalAppData%\MuseDesktop\bridge-log.jsonl`
- Reset the token anytime: close the app, delete `bridge-token.txt`, reopen

## Quick start

- **Just the app:** download, unzip, run, sign in. Done — the bridge stays idle until you set it up.
- **The bridge:** follow [SETUP.md](SETUP.md) (~10 minutes, with your Muse helping). [BRIDGE.md](BRIDGE.md) documents the design and the full endpoint list.

## Build from source

```powershell
git clone <this repo>
cd muse-desktop-windows
dotnet publish MuseDesktop.csproj -c Release -r win-arm64 --self-contained
# x64 instead:  -r win-x64
```

Output lands in `bin\Release\net8.0-windows\<rid>\publish\`. The project is a single .NET 8 WinForms app (`Program.cs`, `MainForm.cs`, `BridgeServer.cs`, `BridgeApps.cs`, `ExpressForm.cs`, `GxButton.cs`) with no third-party dependencies beyond WebView2.

## Security — read this before enabling the bridge

The bridge deliberately gives your Muse broad control of the PC it runs on: files, programs, and app automation. That's the point of the project, and it means the safety model matters:

- **Private network only.** Run it over Tailscale (or another private VPN/LAN you trust). Never port-forward port 8765 or expose it to the internet.
- **The token is the keys.** Treat `bridge-token.txt` like a password. Share it with your Muse through a secure channel, never in plain chat or a screenshot.
- **Pause is real.** If anything looks off, tray → Pause bridge (or close the app) stops all calls immediately, and the audit log shows everything that ran.
- You are responsible for what you ask your agent to do with it. Start with read-only tasks (organize, report) before destructive ones.

## Project layout

```
MuseDesktop.csproj   .NET 8 WinForms project (win-arm64, self-contained)
Program.cs           entry point
MainForm.cs          app window, sidebar, tray, bridge status UI
BridgeServer.cs      the bridge: HTTP/JSON API, auth, audit log
BridgeApps.cs        Resolve + Express routes
ExpressForm.cs       bridge-owned Adobe Express window
GxButton.cs          sidebar button control
helpers/             resolve_helper.py — Resolve Studio scripting helper
lua/                 Resolve Free-edition Lua scripts (see lua/README.md)
BRIDGE.md            bridge design + endpoint reference
SETUP.md             step-by-step bridge setup
```

## License

MIT — see [LICENSE](LICENSE). Use it, fork it, improve it. If you build something cool with it, a shout-out to Shepard Bros Films is appreciated but not required.

</details>
