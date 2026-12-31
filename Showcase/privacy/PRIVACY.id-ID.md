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
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.id-ID.md"><strong>Bahasa Indonesia</strong></a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.th-TH.md">ไทย</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ms-MY.md">Bahasa Melayu</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.fil-PH.md">Filipino</a>
</p>

# Pemberitahuan Privasi TileWall

TileWall adalah peluncur ubin desktop Windows gratis dan sumber terbuka yang berjalan secara lokal di perangkat Anda. Aplikasi ini tidak memerlukan akun atau login, bebas iklan dan telemetri, serta tidak pernah mengunggah data pribadi Anda ke pengembang.

## 1. Data Lokal (Hanya di Memori vs. Hanya di Disk Lokal)

- **Hanya disimpan di memori — tidak pernah ditulis ke disk, dicatat di log, atau diunggah:**
  - Teks dan lencana notifikasi aplikasi yang dibaca saat Anda mengaktifkan **Hubungkan notifikasi sistem** (hanya baca saat dinding terlihat).
  - Konten ubin langsung bawaan Windows yang dibaca saat **Efek langsung ubin Windows** aktif (hanya baca saat dinding terlihat).
  - Tangkapan layar latar sementara untuk efek buram Acrylic (dapat memuat konten jendela lain dan hanya digunakan untuk perenderan langsung).
  - Pencarian kota yang belum dikonfirmasi di halaman cuaca.
- **Hanya disimpan di disk lokal (`%LOCALAPPDATA%\TileWall`) — tidak pernah dikirim ke pengembang:**
  - Tata letak dinding, grup, pengaturan, tempat sampah ubin yang dilepas, gambar lokal, dan cache ikon.
  - Info aplikasi terpasang, pintasan menu Mulai dan desktop, jalur file/folder, foto akun Windows, serta catatan pemasangan sistem (untuk grup **Baru saja**); cache impor dapat memuat SID akun Windows saat ini dan jalur lokal.
  - Kota cuaca yang Anda konfirmasi secara manual beserta cache prakiraannya, serta log lokal (dapat berisi jalur file dan detail kesalahan).

## 2. Aktivitas Jaringan & Layanan Pihak Ketiga

- **Tanpa pelacakan atau pengumpulan data:** TileWall bebas iklan, analitik, dan telemetri serta tidak mengirim data ke server pengembang.
- **Pemeriksaan pembaruan (dapat dimatikan di Pengaturan):** Saat **Periksa pembaruan otomatis** aktif, edisi Microsoft Store memeriksa pembaruan melalui Windows `StoreContext`; edisi non-Store (EXE / Portabel) mengirim permintaan GET anonim tanpa cookie ke GitHub API (`api.github.com/repos/GitRuozhi/TileWall/releases/latest`, hanya `User-Agent: TileWall`), tanpa pengenal pribadi atau perangkat serta tanpa mengunduh atau memasang otomatis. Indikator pembaruan sistem di bilah samping hanya membaca status Windows Update lokal.
- **Informasi geografis & lokasi:** TileWall **hanya menerima informasi geografis atau lokasi yang Anda masukkan atau pilih secara manual dan tidak pernah mengambil lokasi secara otomatis** (tidak memakai layanan lokasi Windows dan tidak menebak lokasi dari IP). Hanya setelah Anda menambahkan dan mengonfirmasi ubin cuaca secara manual, kota, kode wilayah, atau ID stasiun yang dipilih dikirim ke penyedia cuaca terkait (Visual Crossing Weather, UApiPro, atau Deutscher Wetterdienst), yang akan menerima alamat IP koneksi Anda.
- **Akses atas tindakan pengguna & komponen Microsoft:** Koneksi eksternal hanya terjadi saat Anda mengklik ubin web atau jalur jaringan. Penginstal EXE hanya mengunduh `.NET` dan `Windows App Runtime` dari Microsoft jika dependensi belum tersedia. Untuk komponen Microsoft WinUI bawaan, lihat [pemberitahuan pengumpulan data WinUI](https://github.com/microsoft/microsoft-ui-xaml/blob/main/privacy.md).

## 3. Berbagi, Penyimpanan & Penghapusan

- **Ekspor & berbagi:** Paket dinding (ZIP) yang diekspor dapat berisi jalur target, URL, dan gambar kustom tanpa enkripsi tambahan; lokasi dan cache cuaca otomatis dikecualikan saat ekspor. Periksa paket dan log sebelum membagikannya.
- **Penyimpanan:** Data lokal disimpan di `%LOCALAPPDATA%\TileWall` dan dipertahankan setelah pencopotan pemasangan agar tata letak tetap aman saat dipasang ulang atau diperbarui.
- **Penghapusan:** Gunakan reset di Pengaturan, atau keluar sepenuhnya dari TileWall lalu hapus folder `%LOCALAPPDATA%\TileWall` untuk menghapus semua data lokal. Salinan yang diekspor atau dibagikan secara terpisah harus dikelola sendiri.
- **Kontak:** Email `ilygalley@outlook.com` · Halaman proyek: https://github.com/GitRuozhi/TileWall · Terakhir diperbarui: 2026-12-31
