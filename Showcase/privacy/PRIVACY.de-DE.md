<p align="center">
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.en-US.md">English</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-CN.md">简体中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-TW.md">繁體中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ja-JP.md">日本語</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ko-KR.md">한국어</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.de-DE.md"><strong>Deutsch</strong></a> ·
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

# TileWall Datenschutzerklärung

TileWall ist ein kostenloser, quelloffener Windows-Desktop-Kachel-Launcher, der lokal auf Ihrem Gerät läuft. Er erfordert weder Konto noch Anmeldung, enthält keine Werbung oder Telemetrie und überträgt keine personenbezogenen Daten an den Entwickler.

## 1. Lokale Daten (nur im Arbeitsspeicher vs. nur auf der Festplatte)

- **Nur im Arbeitsspeicher — wird niemals auf die Festplatte geschrieben, protokolliert oder hochgeladen:**
  - App-Benachrichtigungstexte und Badges bei aktiviertem **Systembenachrichtigungen verbinden** (nur lesend, solange die Wand sichtbar ist).
  - Native Windows-Live-Kachel-Inhalte bei aktiviertem **Windows-Kachel-Live-Effekte** (nur lesend, solange die Wand sichtbar ist).
  - Temporäre Bildschirmaufnahmen für Acryl-Unschärfeeffekte (können Inhalte anderer Fenster enthalten und dienen ausschließlich der Live-Darstellung).
  - Unbestätigte Stadtsuchen im Wetter-Dialog.
- **Nur lokal auf der Festplatte (`%LOCALAPPDATA%\TileWall`) gespeichert — niemals an den Entwickler übertragen:**
  - Wand-Layouts, Gruppen, Einstellungen, Papierkorb für gelöste Kacheln, lokale Bilder und Symbol-Caches.
  - Installierte App-Metadaten, Startmenü- und Desktop-Verknüpfungen, Datei- und Ordnerpfade, Windows-Kontobild sowie Installationsverlauf (für die Gruppe **Gerade eben**); Import-Caches können die aktuelle Windows-Konto-SID und lokale Pfade enthalten.
  - Manuell bestätigte Wetterorte, zwischengespeicherte Vorhersagen sowie lokale Protokolle (können Dateipfade und Fehlerdetails enthalten).

## 2. Netzwerkaktivität & Dienste Dritter

- **Kein Tracking:** TileWall enthält keine Werbung, Analyse oder Telemetrie und sendet keine Daten an Entwickler-Server.
- **Update-Prüfung (in den Einstellungen abschaltbar):** Bei aktiviertem **Automatisch nach Updates suchen** fragt die Microsoft-Store-Edition Updates über Windows `StoreContext` ab; Nicht-Store-Editionen (EXE / Portable) senden eine anonyme, Cookie-freie GET-Anfrage an die GitHub-API (`api.github.com/repos/GitRuozhi/TileWall/releases/latest`, nur `User-Agent: TileWall`), ohne Personen- oder Gerätekennungen und ohne automatisches Herunterladen oder Installieren. Der Windows-Update-Hinweis in der Seitenleiste liest nur den lokalen Windows-Update-Status.
- **Geografie- & Standortdaten:** TileWall **verwendet ausschließlich Standort- oder Ortsangaben, die Sie selbst manuell eingeben oder auswählen — es ermittelt Ihren Standort niemals automatisch** (keine Windows-Ortungsdienste, keine IP-Standortbestimmung). Nur wenn Sie eine Wetterkachel manuell hinzufügen und bestätigen, wird der gewählte Ort, Gebietscode oder die Stations-ID an den jeweiligen Wetteranbieter (Visual Crossing Weather, UApiPro oder Deutscher Wetterdienst) gesendet; dieser erhält dabei Ihre Verbindungs-IP-Adresse.
- **Nutzerinitiierte Verbindungen & Microsoft-Komponenten:** Externe Verbindungen entstehen beim Öffnen von Web-Kacheln oder Netzwerkpfaden. Der EXE-Installer lädt `.NET` und `Windows App Runtime` nur bei fehlenden Abhängigkeiten direkt von Microsoft. Zu enthaltenen Microsoft-WinUI-Komponenten siehe den [WinUI-Hinweis zur Datenerfassung](https://github.com/microsoft/microsoft-ui-xaml/blob/main/privacy.md).

## 3. Teilen, Aufbewahrung & Löschung

- **Export & Teilen:** Exportierte Wand-Pakete (ZIP) können Zielpfade, URLs und eigene Bilder unverschlüsselt enthalten; Wetterorte und Wetter-Caches werden beim Export automatisch entfernt. Prüfen Sie Pakete und Protokolle vor der Weitergabe.
- **Aufbewahrung:** Lokale Daten verbleiben in `%LOCALAPPDATA%\TileWall` auch nach der Deinstallation, damit Layouts bei Neuinstallation oder Upgrade erhalten bleiben.
- **Löschung:** Nutzen Sie das Zurücksetzen in den Einstellungen oder beenden Sie TileWall vollständig und löschen Sie `%LOCALAPPDATA%\TileWall`, um alle lokalen Daten zu entfernen. Extern exportierte oder geteilte Kopien müssen separat verwaltet werden.
- **Kontakt:** E-Mail `ilygalley@outlook.com` · Projektseite: https://github.com/GitRuozhi/TileWall · Stand: 2026-12-31
