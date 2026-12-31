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
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.tr-TR.md"><strong>Türkçe</strong></a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.vi-VN.md">Tiếng Việt</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.id-ID.md">Bahasa Indonesia</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.th-TH.md">ไทย</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ms-MY.md">Bahasa Melayu</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.fil-PH.md">Filipino</a>
</p>

# TileWall Gizlilik Bildirimi

TileWall, cihazınızda yerel olarak çalışan ücretsiz ve açık kaynaklı bir Windows masaüstü kutucuk başlatıcısıdır. Hesap veya giriş gerektirmez, reklam ya da telemetri içermez ve kişisel verilerinizi geliştiriciye asla göndermez.

## 1. Yerel Veriler (Yalnızca Bellek / Yalnızca Yerel Disk)

- **Yalnızca bellekte tutulur — asla diske yazılmaz, günlüğe kaydedilmez veya yüklenmez:**
  - **Sistem bildirimlerini bağla** etkinleştirildiğinde okunan uygulama bildirim metinleri ve rozetleri (yalnızca duvar görünürken salt okunur).
  - **Windows kutucuğu canlı efektleri** etkinken okunan yerel Windows canlı kutucuk içerikleri (yalnızca duvar görünürken salt okunur).
  - Akrilik (Acrylic) bulanıklık efektleri için geçici olarak yakalanan arka plan ekran görüntüleri (diğer pencerelerin içeriğini barındırabilir, yalnızca anlık çizim için kullanılır).
  - Hava durumu ekranında onaylanmamış şehir aramaları.
- **Yalnızca yerel diskinizde (`%LOCALAPPDATA%\TileWall`) saklanır — geliştiriciye gönderilmez:**
  - Duvar düzenleriniz, gruplar, ayarlar, sabitlenmemiş geri dönüşüm kutusu, yerel özel görseller ve simge önbellekleri.
  - Kutucukları göstermek, içe aktarmak ve yönetmek için okunan yüklü uygulama bilgileri, Başlat menüsü ve masaüstü kısayolları, dosya/klasör yolları, Windows hesap resmi ve sistem kurulum kayıtları (**Az önce** grubu için); içe aktarma önbellekleri mevcut Windows hesap SID'sini ve yerel yolları içerebilir.
  - Elle onayladığınız hava durumu şehirleri, tahmin önbellekleri ve yerel çalışma günlükleri (dosya yolları ve hata bilgileri içerebilir).

## 2. Ağ Etkinliği ve Üçüncü Taraf Hizmetler

- **İzleme veya veri toplama yok:** Reklam, analiz veya telemetri yoktur; geliştirici sunucularına hiçbir veri gönderilmez.
- **Güncelleme denetimi (Ayarlar'dan kapatılabilir):** **Güncellemeler için otomatik olarak bak** açıkken Microsoft Store sürümü Windows `StoreContext` üzerinden güncelleme sorgular; Store dışı sürümler (EXE / Taşınabilir), GitHub API'sine (`api.github.com/repos/GitRuozhi/TileWall/releases/latest`, yalnızca `User-Agent: TileWall`) çerezsiz anonim bir GET isteği gönderir; kişisel veya cihaz kimliği paylaşmaz ve otomatik indirme/kurulum yapmaz. Kenar çubuğundaki Windows Update göstergesi yalnızca yerel Windows Update durumunu okur.
- **Coğrafi ve konum bilgileri:** TileWall **yalnızca kullanıcının bizzat girdiği veya elle seçtiği konum bilgilerini kabul eder, konumu asla otomatik olarak almaz** (Windows Konum Hizmetleri veya IP tabanlı konum tahmini kullanılmaz). Yalnızca bir hava durumu kutucuğu ekleyip onayladığınızda seçilen şehir, bölge kodu veya istasyon kimliği ilgili hava durumu sağlayıcısına (Visual Crossing Weather, UApiPro veya Deutscher Wetterdienst) gönderilir ve sağlayıcı bağlantı IP adresinizi alır.
- **Kullanıcı odaklı erişim ve Microsoft bileşenleri:** Yalnızca bir web kutucuğuna veya ağ yoluna tıkladığınızda dış bağlantı kurulur. EXE yükleyici yalnızca eksik bağımlılık varsa `.NET` ve `Windows App Runtime` bileşenlerini Microsoft'un resmi kaynaklarından indirir. Birlikte gelen Microsoft WinUI bileşenleri için [WinUI veri toplama bildirimine](https://github.com/microsoft/microsoft-ui-xaml/blob/main/privacy.md) bakın.

## 3. Paylaşım, Saklama ve Silme

- **Dışa aktarma ve paylaşım:** Dışa aktardığınız duvar paketleri (ZIP), ek şifreleme olmadan hedef yolları, URL'leri ve özel görselleri içerebilir; hava durumu konumları ve önbellekleri dışa aktarmada otomatik olarak çıkarılır. Paylaşmadan önce paketleri ve günlükleri gözden geçirin.
- **Saklama:** Yerel veriler `%LOCALAPPDATA%\TileWall` klasöründe saklanır ve yeniden kurulum veya yükseltmede korunması için kaldırma sonrasında silinmez.
- **Silme:** Ayarlar'dan sıfırlama yapabilir veya TileWall'dan tamamen çıkıp `%LOCALAPPDATA%\TileWall` klasörünü silerek tüm yerel verileri temizleyebilirsiniz. Dışa aktardığınız veya paylaştığınız kopyalar ayrıca yönetilmelidir.
- **İletişim:** E-posta `ilygalley@outlook.com` · Proje sayfası: https://github.com/GitRuozhi/TileWall · Son güncelleme: 2026-12-31
