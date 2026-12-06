# macOS Installer Drop-Zone & Extraction Notes

Place or copy macOS `Muse*.dmg` / `Muse*.zip` files here (gitignored).

## Extracting `.dmg` on Windows

```powershell
# Using 7-Zip (recommended)
7z x "<path-to-Muse-15.0.dmg>" -o"mac-analysis\extracted" -y
```

See `docs/MAC_PROTOCOL_SPEC.md` (once extracted) for the full analysis of `Muse.app`.
