# Nova Browser — Portable Release Quick Start

This guide explains what's in the portable package and how to get running in a minute.

## What's in the zip

Unzipping `nova-browser-vX.Y.Z-windows-portable.zip` gives a single `Nova` folder:

```text
Nova/
├── Nova.exe                          # the browser (self-contained — no .NET install needed)
├── Assets/                           # built-in pages & scripts
│   ├── ntp.html                      #   new tab page
│   ├── reader.html                   #   reading mode
│   ├── tv.html                       #   video helper
│   ├── hls.min.js                    #   HLS playback
│   └── translate.js                  #   page translation
└── Microsoft.Web.WebView2.*.xml      # WebView2 SDK docs (not needed at runtime)
```

- **No installer, no registry, no .NET.** Unzip anywhere and double-click `Nova.exe`.
- The engine is **WebView2 (Edge/Chromium)** and is *not* bundled — Nova uses the WebView2 Runtime already on your machine.

## Requirements

- Windows 10 (build 19041) or Windows 11
- Microsoft Edge WebView2 Runtime
  - Windows 11 and recent Windows 10 builds ship with it.
  - If yours is missing it, install the Evergreen WebView2 Runtime once, then just relaunch Nova.

## First run

1. Unzip the package to any folder you like (e.g. `D:\Nova`).
2. Double-click `Nova.exe`.
3. On first launch Nova creates its data folder `%LocalAppData%\Nova` and loads the WebView2 runtime.

That's it — you're browsing.

## Where your data lives

Everything user-specific is stored under `%LocalAppData%\Nova` (open it via `Win+R` → `%LocalAppData%\Nova`):

| Path | Contents |
|------|----------|
| `WebView2\` | cookies, cache, history, login state |
| `settings.json` | homepage, search engine, language, theme |
| `bookmarks.json` | your bookmarks |
| `crash.log` | unhandled-exception log (diagnostics only) |

Because data is **outside** the app folder, moving or deleting the `Nova` folder never touches your data.

## Updating

1. Download the new `nova-browser-vX.Y.Z-windows-portable.zip`.
2. Unzip it and overwrite the old `Nova` folder (or unzip to a fresh folder).
3. Launch `Nova.exe`. Your settings, bookmarks, and logins carry over automatically.

## Factory reset

To start completely fresh (clear cookies, cache, history, settings, bookmarks):

1. Close Nova.
2. Delete the `%LocalAppData%\Nova` folder.
3. Relaunch `Nova.exe` — it recreates the folder from scratch.

To keep settings but clear browsing data only, delete just the `WebView2` subfolder.

## Isolated mode

Nova's isolated (private) mode uses a separate temporary `UserDataFolder`, so nothing it does is written to your normal profile. Use it for sensitive browsing; closing the session wipes it.

## Troubleshooting

- **Won't start / blank page:** the WebView2 Runtime is missing or too old — install/update it and relaunch.
- **Want to move the app:** just move the `Nova` folder. No reinstall, no data loss.
- **After a crash:** Nova restores your last session (open tabs) on the next launch.

## Notes

- The portable build is **self-contained**: it includes the .NET runtime, so the target machine doesn't need .NET installed.
- It is **not** a single magic file — keep the whole `Nova` folder together (don't move `Nova.exe` out of its folder).
