<p align="center">
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.en-US.md">English</a> ·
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
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.fil-PH.md"><strong>Filipino</strong></a>
</p>

# Abiso sa Privacy ng TileWall

Ang TileWall ay isang libre at open-source na desktop tile launcher para sa Windows na tumatakbo nang lokal sa iyong device. Hindi ito nangangailangan ng account o pag-login, walang mga ad o telemetry, at kailanman ay hindi nagpapadala ng iyong personal na data sa developer.

## 1. Lokal na Data (Memory Lang vs. Lokal na Disk Lang)

- **Nananatili lamang sa memory — hindi kailanman isinusulat sa disk, nire-record sa log, o ina-upload:**
  - Teksto at badge ng mga notification ng app kapag naka-on ang **Ikonekta ang mga notification ng system** (read-only habang nakikita ang wall).
  - Native na nilalaman ng Windows live tile kapag naka-on ang **Live na epekto ng Windows tile** (read-only habang nakikita ang wall).
  - Pansamantalang kuha ng background ng screen para sa mga Acrylic blur effect (maaaring maglaman ng ibang window at ginagamit lamang para sa live na pag-render).
  - Mga hindi pa nakumpirmang paghahanap ng lungsod sa pahina ng panahon.
- **Naka-save lamang sa iyong lokal na disk (`%LOCALAPPDATA%\TileWall`) — hindi kailanman ipinapadala sa developer:**
  - Mga layout ng wall, grupo, setting, recycle bin ng mga in-unpin na tile, lokal na custom na larawan, at cache ng icon.
  - Impormasyon ng mga naka-install na app, shortcut sa Start menu at desktop, mga path ng file/folder, larawan ng Windows account, at talaan ng pag-install ng system (para sa grupong **Kadarating lang**); maaaring maglaman ang mga cache ng pag-import ng kasalukuyang SID ng Windows account at mga lokal na path.
  - Mga lungsod ng panahon na manu-mano mong kinumpirma at mga naka-cache na ulat, pati mga lokal na log (maaaring maglaman ng mga file path at detalye ng error).

## 2. Aktibidad sa Network at Mga Serbisyo ng Third-Party

- **Walang pagsubaybay o pangongolekta ng data:** Walang ad, analytics, o telemetry ang TileWall at hindi nagpapadala ng anumang data sa server ng developer.
- **Pagsuri ng update (maaaring i-off sa Mga Setting):** Kapag naka-on ang **Awtomatikong suriin para sa mga update**, nagtatanong ang edisyong Microsoft Store sa pamamagitan ng Windows `StoreContext`; ang mga hindi Store na edisyon (EXE / Portable) ay nagpapadala ng anonymous na GET request na walang cookie sa GitHub API (`api.github.com/repos/GitRuozhi/TileWall/releases/latest`, `User-Agent: TileWall` lang), nang walang personal o device identifier at walang awtomatikong pag-download o pag-install. Binabasa lamang ng indicator ng system update sa sidebar ang lokal na status ng Windows Update.
- **Impormasyon sa heograpiya at lokasyon:** Tumatanggap lamang ang TileWall ng **impormasyong pangheograpiya o lokasyon na manu-manong inilagay o pinili ng user at kailanman ay hindi awtomatikong kumukuha ng lokasyon** (walang Windows Location Services, walang IP geolocation). Kapag manu-mano ka lang nagdagdag at nagkumpirma ng weather tile ipinapadala ang napiling lungsod, administrative code, o station ID sa kaukulang weather provider (Visual Crossing Weather, UApiPro, o Deutscher Wetterdienst), na makakatanggap ng iyong IP address ng koneksyon.
- **Access na sinimulan ng user at mga bahagi ng Microsoft:** Nagaganap ang panlabas na koneksyon kapag nag-click ka ng web tile o network path. Nagda-download lamang ang EXE installer ng `.NET` at `Windows App Runtime` mula sa Microsoft kapag kulang ang kinakailangang bahagi. Para sa mga kasamang bahagi ng Microsoft WinUI, tingnan ang [abiso sa pangongolekta ng data ng WinUI](https://github.com/microsoft/microsoft-ui-xaml/blob/main/privacy.md).

## 3. Pagbabahagi, Pagpapanatili at Pagbura

- **Pag-export at pagbabahagi:** Ang mga wall package (ZIP) na iyong ine-export ay maaaring maglaman ng mga target path, URL, at custom na larawan nang walang dagdag na encryption; awtomatikong inaalis ang lokasyon at cache ng panahon sa pag-export. Suriin ang mga package at log bago ibahagi.
- **Pagpapanatili:** Naka-save ang lokal na data sa `%LOCALAPPDATA%\TileWall` at pinapanatili pagkatapos mag-uninstall upang mapanatili ang iyong mga layout sa muling pag-install o pag-upgrade.
- **Pagbura:** Gamitin ang pag-reset sa Mga Setting, o ganap na isara ang TileWall at burahin ang `%LOCALAPPDATA%\TileWall` upang alisin ang lahat ng lokal na data. Ang mga kopyang na-export o naibahagi sa labas ay kailangang pamahalaan nang hiwalay.
- **Makipag-ugnayan:** Email `ilygalley@outlook.com` · Pahina ng proyekto: https://github.com/GitRuozhi/TileWall · Huling na-update: 2026-12-31
