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
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ms-MY.md"><strong>Bahasa Melayu</strong></a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.fil-PH.md">Filipino</a>
</p>

# Notis Privasi TileWall

TileWall ialah pelancar jubin desktop Windows percuma dan sumber terbuka yang berjalan secara setempat pada peranti anda. Ia tidak memerlukan akaun atau log masuk, bebas iklan dan telemetri, serta tidak pernah memuat naik data peribadi anda kepada pembangun.

## 1. Data Setempat (Memori Sahaja vs. Cakera Setempat Sahaja)

- **Disimpan dalam memori sahaja — tidak pernah ditulis ke cakera, direkod dalam log atau dimuat naik:**
  - Teks dan lencana pemberitahuan aplikasi yang dibaca apabila anda mengaktifkan **Sambungkan pemberitahuan sistem** (baca sahaja semasa dinding dipaparkan).
  - Kandungan jubin langsung asli Windows yang dibaca apabila **Kesan langsung jubin Windows** diaktifkan (baca sahaja semasa dinding dipaparkan).
  - Tangkapan latar skrin sementara untuk kesan kabur Acrylic (mungkin mengandungi kandungan tetingkap lain, digunakan semata-mata untuk pemaparan langsung).
  - Carian bandar yang belum disahkan dalam halaman cuaca.
- **Disimpan pada cakera setempat anda sahaja (`%LOCALAPPDATA%\TileWall`) — tidak pernah dihantar kepada pembangun:**
  - Susun atur dinding, kumpulan, tetapan, tong kitar semula jubin dinyahpin, imej setempat dan cache ikon.
  - Maklumat aplikasi dipasang, pintasan menu Mula dan desktop, laluan fail/folder, gambar akaun Windows serta rekod pemasangan sistem (untuk kumpulan **Baru sahaja**); cache import mungkin mengandungi SID akaun Windows semasa dan laluan setempat.
  - Bandar cuaca yang anda sahkan secara manual bersama cache ramalannya, serta log setempat (mungkin mengandungi laluan fail dan butiran ralat).

## 2. Aktiviti Rangkaian & Perkhidmatan Pihak Ketiga

- **Tiada penjejakan atau pengumpulan data:** TileWall tidak mempunyai iklan, analitik atau telemetri dan tidak menghantar data ke mana-mana pelayan pembangun.
- **Semakan kemas kini (boleh dimatikan dalam Tetapan):** Apabila **Semak secara automatik untuk kemas kini** diaktifkan, edisi Microsoft Store menyemak melalui Windows `StoreContext`; edisi bukan Store (EXE / Mudah Alih) menghantar permintaan GET tanpa nama dan tanpa kuki ke API GitHub (`api.github.com/repos/GitRuozhi/TileWall/releases/latest`, hanya `User-Agent: TileWall`), tanpa pengecam peribadi atau peranti serta tanpa memuat turun atau memasang secara automatik. Penunjuk kemas kini sistem pada bar sisi hanya membaca status Windows Update setempat.
- **Maklumat geografi & lokasi:** TileWall **hanya menerima maklumat geografi atau lokasi yang dimasukkan atau dipilih secara manual oleh pengguna dan tidak pernah mendapatkan lokasi secara automatik** (tiada perkhidmatan lokasi Windows, tiada geolokasi IP). Hanya selepas anda menambah dan mengesahkan jubin cuaca secara manual, bandar, kod wilayah atau ID stesen yang dipilih dihantar kepada penyedia cuaca berkaitan (Visual Crossing Weather, UApiPro atau Deutscher Wetterdienst), yang akan menerima alamat IP sambungan anda.
- **Akses atas tindakan pengguna & komponen Microsoft:** Sambungan luar berlaku apabila anda mengklik jubin web atau laluan rangkaian. Pemasang EXE hanya memuat turun `.NET` dan `Windows App Runtime` daripada Microsoft apabila kebergantungan tiada. Untuk komponen Microsoft WinUI yang disertakan, lihat [notis pengumpulan data WinUI](https://github.com/microsoft/microsoft-ui-xaml/blob/main/privacy.md).

## 3. Perkongsian, Penyimpanan & Pemadaman

- **Eksport & perkongsian:** Pakej dinding (ZIP) yang dieksport mungkin mengandungi laluan sasaran, URL dan imej tersuai tanpa penyulitan tambahan; lokasi dan cache cuaca dikecualikan secara automatik semasa eksport. Semak pakej dan log sebelum berkongsi.
- **Penyimpanan:** Data setempat disimpan dalam `%LOCALAPPDATA%\TileWall` dan dikekalkan selepas nyahpasang supaya susun atur kekal apabila dipasang semula atau dinaik taraf.
- **Pemadaman:** Gunakan tetapan semula dalam Tetapan, atau keluar sepenuhnya daripada TileWall dan padamkan `%LOCALAPPDATA%\TileWall` untuk membuang semua data setempat. Salinan yang dieksport atau dikongsi secara berasingan perlu diuruskan sendiri.
- **Hubungi:** E-mel `ilygalley@outlook.com` · Halaman projek: https://github.com/GitRuozhi/TileWall · Kemas kini terakhir: 2026-12-31
