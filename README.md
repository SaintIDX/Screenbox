# ScreenBox

A lightweight, always-on-top screen capture tool for Windows. The window itself defines the capture area — position and resize it over what you want to capture.

## Versions

| Folder | Description |
|--------|-------------|
| [`screenbox/`](screenbox/) | Python / PyQt5 prototype |
| [`ScreenBoxCS/`](ScreenBoxCS/) | C# WPF rewrite (v0) |
| [`ScreenBoxCS_v1/`](ScreenBoxCS_v1/) | C# WPF — v1 with improvements |

## Features (v1)

- **Overlay capture** — the window IS the capture region, no separate area selection
- **Capture buffer** — keep multiple captures in memory, navigate with ← →
- **WGC capture** — Windows.Graphics.Capture API for hardware-accelerated / HDR content
- **Auto-interval capture** — timelapse / monitoring mode
- **Auto-export** — save each capture automatically to a folder
- **Global hotkey** — Ctrl+Shift+X captures from anywhere
- **AutoSnap** — snap overlay to the foreground window (zero CPU when idle)
- **Zoom** — mouse wheel zoom on captured image
- **Drag & drop** — import images by dropping onto the window
- **Clipboard import** — Ctrl+V pastes from clipboard (toggle)
- **Drag out** — drag a captured image out to any app
- **Right-click menu** — Copy / Delete / Export this image / Rename
- **Image naming** — F2 rename for any buffered image (toggle)
- **Thumbnail strip** — filmstrip view of all buffered images (toggle)
- **Export** — PNG, JPEG, or multi-page PDF
- **Privacy** — no cloud, no telemetry, secure delete option

## Requirements

- Windows 10 1803+ (build 17134) for WGC capture; Windows 7+ for GDI fallback
- .NET 8 SDK
- Visual Studio 2022 (open `.csproj`, restore NuGet packages, build)

## Building

```
# Open in Visual Studio:
ScreenBoxCS_v1/ScreenBox.csproj

# Or from command line (requires .NET 8 SDK):
cd ScreenBoxCS_v1
dotnet build
dotnet run
```

## Settings

Settings are stored in `%AppData%\ScreenBox\settings.json`. Deleted automatically if the app is uninstalled.

## License

MIT
