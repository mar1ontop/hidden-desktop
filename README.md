# Hidden

Hidden is a Windows desktop app for discovering and reading manga, manhwa, and light novels, and watching anime, with 100+ supported sources available within the app. It includes offline chapters and episodes, optional account sync, reading and watching progress, Discord Rich Presence, and a customizable dark theme.

## Download and install

1. Open [the latest release](https://github.com/mar1ontop/hidden-desktop/releases/latest).
2. Download and run [Hidden-win-Setup.exe](https://github.com/mar1ontop/hidden-desktop/releases/latest/download/Hidden-win-Setup.exe).

Hidden is built for 64-bit Windows 10 and 11. You can also download the portable ZIP from the same release if you prefer not to run the installer.

## Features

- Browse manga, manhwa, manhua, light novels, and anime from 100+ supported sources, all available within the app.
- Read or watch online, or download chapters and episodes for offline use.
- Keep bookmarks and reading or watching progress, with optional account sync.
- Use the light-novel narrator, Discord Rich Presence, and customizable dark theme.

Cloud sync is optional. Source builds run in local-only mode unless configured for cloud access; local reading, watching, and downloads remain available.

## Screenshots

### Home

![Hidden home window](screenshots/main-window.jpg)

### Manga series details (AsuraScans)

![AsuraScans manga series page](screenshots/series-window.jpg)

### Reader

![Manga reader](screenshots/manga-reader.jpg)

## Requirements

- Windows 10 or 11, 64-bit
- .NET 10 SDK
- Python 3.12 for source adapters
- Microsoft Edge WebView2 Runtime for anime playback

## Build from source

```powershell
dotnet build rewrite/Nf10.Desktop/Nf10.Desktop.csproj -c Release
```

Run the desktop app with:

```powershell
dotnet run --project rewrite/Nf10.Desktop/Nf10.Desktop.csproj -c Release
```

The Python source adapters are in `backend/`. Their pinned dependencies are listed in `backend/requirements.txt`. The app can download and configure its supported Python runtime on first use.

## Cloud features

Cloud sync is optional. This repository contains the desktop client; backend implementation and operational deployment materials are maintained separately. See [docs/SUPABASE.md](docs/SUPABASE.md) for security boundaries and general guidance.

## Privacy and safety

Scrapers retrieve content from third-party sites, whose availability and behavior can change. Use sources and content in accordance with their terms and applicable law. Keep personal data and credentials out of issues, logs, screenshots, and source changes.

## License

This project is distributed under the MIT License. See [LICENSE](LICENSE).

