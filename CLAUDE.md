# CLAUDE.md — Muse Desktop for Windows

See [`AGENTS.md`](AGENTS.md) for the full project guide shared across **Antigravity**, **Codex**, and **Claude Code**.

## Quick Start for Claude Code

1. Read [`docs/PROGRESS.md`](docs/PROGRESS.md), [`docs/ARCHITECTURE_AND_FINDINGS.md`](docs/ARCHITECTURE_AND_FINDINGS.md), and [`docs/ROADMAP_V4_TASKS.md`](docs/ROADMAP_V4_TASKS.md).
2. Check if the user has placed a macOS `Muse.dmg` / `.app` archive inside [`mac-analysis/`](mac-analysis/).
3. Claim an unstarted task in `docs/ROADMAP_V4_TASKS.md` (mark it `IN_PROGRESS` in `docs/PROGRESS.md` so parallel agents don't collide).
4. Always build & verify using:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\scripts\build-and-test.ps1
   ```
   *(Never invoke bare `dotnet` — the system PATH points to .NET 6 instead of `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe` SDK 8.0.428.)*
5. Update `docs/PROGRESS.md` with exact observed test results before concluding.

## Sister edition

[`muse-windows-parity`](https://github.com/xiaozhe7772222/muse-windows-parity) (**Muse Parity**) is the side-by-side Mac-parity edition cloned from this repo at `7c47757`. It has its own AppId, data folder, install folder, named pipe and Bridge port (8766), so both apps run on one PC. Keep the two editions' identities separate.

## ⚠️ Checklist before pushing to GitHub

1. **Never push to `origin`.** It is the upstream `treshepard/muse-desktop-windows` repository. The downstream public repository is `xiaozhe7772222/muse-desktop-windows`.
2. **Never push the raw `dev/v4-windows-node` history.** Commits before the 2026-12-06 sanitization pass contain local Windows paths, a private OTP helper URL and mail domain, a machine hostname and personal VM / node IDs in their diffs.
3. Publish a single orphan release commit built from the sanitized tree (`git commit-tree HEAD^{tree}` or `git checkout --orphan github-main`), scan it, and push only that branch as `main`.
4. Before pushing, confirm `git ls-files` holds zero Meta binaries or bundles (`mac-analysis/extracted/`, `*.dmg`), zero `.dpapi` / `.bin` / `.jsonl` / `publish-x64/`, and that no `C:\Users\<name>` path, token, private domain, VM UUID or node ID appears in the tree or the commit message.
