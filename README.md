# Hidden

Hidden is a Windows desktop app for discovering and reading manga, manhwa, and light novels, and watching anime. It includes offline chapters and episodes, optional account sync, reading and watching progress, Discord Rich Presence, and a customizable dark theme.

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

