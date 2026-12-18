# Sottovoce for Windows

Native Windows 11 desktop dictation app built with **.NET 10 (LTS) + WinUI 3** (unpackaged, self-contained, zero WPF/WinForms dependency) and a Win32 Layered Window + GDI+ floating capsule HUD.

## Modes

- **Remote mode (zero download, works on any Windows PC)**: connect directly to a Sottovoce server running on a Mac, Linux GPU box, or another PC over LAN / Tailscale with a bearer token. `sottovoce-server.exe` is never started in Remote mode.
- **Local mode**: runs the bundled pure-Rust Candle CPU `sottovoce-server.exe` (zero external DLLs) in the background, downloading models on demand via `sottovoce-server.exe models download` into `%USERPROFILE%\.cache\huggingface\hub`. If you already run a standalone or CUDA `sottovoce` server on the configured port (e.g. via `sottovoce start`), the app adopts it automatically.

## Prerequisites (building from source)

- Windows 10 2004+ / Windows 11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- [Rust](https://rustup.rs) with the `x86_64-pc-windows-msvc` toolchain (Visual Studio Build Tools C++ workload)

## Build, test, and package

```powershell
cd windows
.\scripts\build.ps1       # builds sottovoce-server.exe, runs Sottovoce.Tests, builds Sottovoce.App
.\scripts\package.ps1     # publishes self-contained win-x64 folder + Sottovoce-<ver>-win-x64.zip
.\scripts\install.ps1     # installs to %LOCALAPPDATA%\Programs\Sottovoce and creates a Start Menu shortcut
```

## Footprint notes

Unlike `Paste Local` (~290 MB unzipped / ~108 MB zip because its core enabled `<UseWPF>true</UseWPF>`), Sottovoce excludes WPF, WinForms, and unused Windows App SDK AI/ML/Search/Widgets sub-packages (`ExcludeAssets="all"`). Exact published size should be measured on Windows with `package.ps1`.
