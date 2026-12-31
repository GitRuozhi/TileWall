<p align="center">
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.en-US.md"><strong>English</strong></a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-CN.md">简体中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-TW.md">繁體中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ja-JP.md">日本語</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ko-KR.md">한국어</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.de-DE.md">Deutsch</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.fr-FR.md">Français</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.es-ES.md">Español</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.pt-BR.md">Português (Brasil)</a><br>
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ru-RU.md">Русский</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.pl-PL.md">Polski</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.it-IT.md">Italiano</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.tr-TR.md">Türkçe</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.vi-VN.md">Tiếng Việt</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.id-ID.md">Bahasa Indonesia</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.th-TH.md">ไทย</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ms-MY.md">Bahasa Melayu</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.fil-PH.md">Filipino</a>
</p>

# TileWall Privacy Notice

TileWall is a free, open-source Windows desktop tile launcher that runs locally on your device. It requires no account or login, contains no ads or telemetry, and never uploads your personal data to the developer.

## 1. Local Data (Memory-Only vs. Local Disk)

- **Kept in memory only — never written to disk, logged, or uploaded:**
  - App notification text and badges read when you enable **Connect system notifications** (read-only while the wall is visible).
  - Native Windows live tile content read when **Windows tile live effects** is enabled (read-only while the wall is visible).
  - Temporary background screen captures used by Acrylic blur effects (which may include content from other windows, used strictly for live rendering).
  - Unconfirmed city search queries entered in the weather dialog.
- **Stored only on your local disk (`%LOCALAPPDATA%\TileWall`) — never uploaded to the developer:**
  - Your wall layouts, groups, settings, unpinned recycle bin, local custom images, and icon caches.
  - Installed app metadata, Start menu and desktop shortcuts, file and folder paths, Windows account picture, and Windows installation records (for the **Just now** group) read to display, import, and manage tiles; import caches may include your current Windows account SID and local paths.
  - Weather cities you manually confirm and their cached forecasts, plus local runtime logs (which may contain file paths and error details).

## 2. Network Activity & Third-Party Services

- **No tracking or data collection:** TileWall has no ads, analytics, or telemetry and sends no data to any developer server.
- **Update checks (can be turned off in Settings):** When **Automatically check for updates** is enabled, the Microsoft Store edition queries Microsoft Store via Windows `StoreContext`; non-Store editions (EXE / Portable) send a cookie-free anonymous read-only GET request to the GitHub API (`api.github.com/repos/GitRuozhi/TileWall/releases/latest`) with only `User-Agent: TileWall`, transmitting no personal or device identifiers and never downloading or installing updates automatically. The sidebar Windows Update indicator only reads local Windows Update status.
- **Geographic & location data:** TileWall **only accepts geographic or location information that you manually enter or select — it never obtains your location automatically** (no Windows Location Services, no IP-based geolocation). Only after you manually add and confirm a weather tile does TileWall send the chosen city, administrative code, or station ID to that tile's weather provider (Visual Crossing Weather, UApiPro, or Deutscher Wetterdienst), which receives your connection IP address.
- **User-initiated access & Microsoft components:** External connections occur when you click a web tile or network path. The EXE installer downloads `.NET` and `Windows App Runtime` from official Microsoft endpoints only when required dependencies are missing. For bundled Microsoft WinUI components, see the [WinUI data-collection notice](https://github.com/microsoft/microsoft-ui-xaml/blob/main/privacy.md).

## 3. Sharing, Retention & Deletion

- **Export & sharing:** Wall packages (ZIP) you export may contain target paths, URLs, and custom images without additional encryption; weather locations and weather cache data are automatically excluded on export. Review exported wall packages and logs before sharing them.
- **Retention:** Local data is stored in `%LOCALAPPDATA%\TileWall` and retained after uninstalling so your layouts survive reinstalls or upgrades.
- **Deletion:** Use **Restore default settings** / reset in Settings, or fully exit TileWall and delete `%LOCALAPPDATA%\TileWall` to remove all local data. Any copies you exported or shared externally must be managed separately.
- **Contact:** Email `ilygalley@outlook.com` · Project page: https://github.com/GitRuozhi/TileWall · Last updated: 2026-12-31
