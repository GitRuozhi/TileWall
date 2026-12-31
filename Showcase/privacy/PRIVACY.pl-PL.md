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
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.pl-PL.md"><strong>Polski</strong></a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.it-IT.md">Italiano</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.tr-TR.md">Türkçe</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.vi-VN.md">Tiếng Việt</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.id-ID.md">Bahasa Indonesia</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.th-TH.md">ไทย</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ms-MY.md">Bahasa Melayu</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.fil-PH.md">Filipino</a>
</p>

# Informacja o prywatności TileWall

TileWall to darmowy, otwartoźródłowy launcher kafelków dla Windows działający lokalnie na Twoim urządzeniu. Nie wymaga konta ani logowania, nie zawiera reklam ani telemetrii i nigdy nie przesyła Twoich danych osobowych do twórcy.

## 1. Dane lokalne (tylko w pamięci RAM / tylko na dysku lokalnym)

- **Przechowywane wyłącznie w pamięci RAM — nigdy nie zapisywane na dysku, nie logowane i nie przesyłane:**
  - Treść i plakietki powiadomień aplikacji odczytywane po włączeniu **Połącz powiadomienia systemowe** (tylko do odczytu, gdy ściana jest widoczna).
  - Natywna zawartość dynamicznych kafelków Windows odczytywana przy włączonych **Dynamiczne efekty kafelków Windows** (tylko do odczytu, gdy ściana jest widoczna).
  - Tymczasowe zrzuty tła ekranu używane przez efekty rozmycia Acrylic (mogą zawierać treść innych okien i służą wyłącznie do bieżącego renderowania).
  - Niepotwierdzone wyszukiwania miast w oknie pogody.
- **Zapisywane wyłącznie na dysku lokalnym (`%LOCALAPPDATA%\TileWall`) — nigdy nie przesyłane do twórcy:**
  - Układy ściany, grupy, ustawienia, kosz odpiętych kafelków, lokalne obrazy i pamięć podręczna ikon.
  - Informacje o zainstalowanych aplikacjach, skróty z menu Start i pulpitu, ścieżki plików i folderów, obraz konta Windows oraz historia instalacji (dla grupy **Przed chwilą**); pamięć podręczna importu może zawierać SID bieżącego konta Windows i lokalne ścieżki.
  - Ręcznie potwierdzone miasta pogodowe, pamięć podręczna prognoz oraz lokalne dzienniki (mogą zawierać ścieżki plików i szczegóły błędów).

## 2. Aktywność sieciowa i usługi zewnętrzne

- **Brak śledzenia i zbierania danych:** TileWall nie zawiera reklam, analityki ani telemetrii i nie wysyła danych na żadne serwery twórcy.
- **Sprawdzanie aktualizacji (można wyłączyć w Ustawieniach):** Gdy włączono **Automatycznie sprawdzaj aktualizacje**, wersja z Microsoft Store sprawdza aktualizacje przez Windows `StoreContext`; wersje spoza Store (EXE / Portable) wysyłają anonimowe żądanie GET bez plików cookie do API GitHub (`api.github.com/repos/GitRuozhi/TileWall/releases/latest`, tylko `User-Agent: TileWall`), bez identyfikatorów osobowych ani urządzenia i bez automatycznego pobierania czy instalacji. Wskaźnik aktualizacji systemu na pasku bocznym odczytuje tylko lokalny stan Windows Update.
- **Dane geograficzne i lokalizacja:** TileWall **przyjmuje wyłącznie informacje o lokalizacji wpisane lub wybrane ręcznie przez użytkownika i nigdy nie pobiera lokalizacji automatycznie** (nie korzysta z usług lokalizacji Windows ani geolokalizacji po IP). Dopiero po ręcznym dodaniu i potwierdzeniu kafelka pogody wybrane miasto, kod regionu lub identyfikator stacji trafia do dostawcy pogody (Visual Crossing Weather, UApiPro lub Deutscher Wetterdienst), który otrzymuje adres IP połączenia.
- **Połączenia inicjowane przez użytkownika i komponenty Microsoft:** Połączenia zewnętrzne następują po kliknięciu kafelka sieciowego lub ścieżki sieciowej. Instalator EXE pobiera `.NET` i `Windows App Runtime` z oficjalnych serwerów Microsoft tylko w razie braku zależności. W przypadku dołączonych komponentów Microsoft WinUI zobacz [informację o zbieraniu danych WinUI](https://github.com/microsoft/microsoft-ui-xaml/blob/main/privacy.md).

## 3. Udostępnianie, przechowywanie i usuwanie

- **Eksport i udostępnianie:** Eksportowane pakiety ściany (ZIP) mogą zawierać ścieżki docelowe, adresy URL i własne obrazy bez dodatkowego szyfrowania; lokalizacje i pamięć podręczna pogody są automatycznie pomijane przy eksporcie. Sprawdź pakiety i dzienniki przed ich udostępnieniem.
- **Przechowywanie:** Dane lokalne pozostają w `%LOCALAPPDATA%\TileWall` także po odinstalowaniu aplikacji, aby zachować konfigurację przy ponownej instalacji lub aktualizacji.
- **Usuwanie:** Użyj resetu w Ustawieniach lub całkowicie zamknij TileWall i usuń folder `%LOCALAPPDATA%\TileWall`, aby usunąć wszystkie dane lokalne. Osobno wyeksportowane lub udostępnione kopie należy usunąć samodzielnie.
- **Kontakt:** E-mail `ilygalley@outlook.com` · Strona projektu: https://github.com/GitRuozhi/TileWall · Ostatnia aktualizacja: 2026-12-31
