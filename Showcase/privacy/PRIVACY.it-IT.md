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
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.it-IT.md"><strong>Italiano</strong></a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.tr-TR.md">Türkçe</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.vi-VN.md">Tiếng Việt</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.id-ID.md">Bahasa Indonesia</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.th-TH.md">ไทย</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ms-MY.md">Bahasa Melayu</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.fil-PH.md">Filipino</a>
</p>

# Informativa sulla privacy di TileWall

TileWall è un launcher a riquadri gratuito e open source per Windows che funziona localmente sul tuo dispositivo. Non richiede account né accesso, non contiene pubblicità o telemetria e non invia mai i tuoi dati personali allo sviluppatore.

## 1. Dati locali (solo in memoria vs. solo su disco locale)

- **Mantenuti solo in memoria — mai scritti su disco, nei log o caricati online:**
  - Testo e badge delle notifiche letti quando attivi **Collega notifiche di sistema** (sola lettura mentre la parete è visibile).
  - Contenuti nativi dei riquadri animati di Windows letti quando **Effetti animati riquadri Windows** è attivo (sola lettura mentre la parete è visibile).
  - Acquisizioni temporanee dello sfondo per gli effetti di sfocatura Acrylic (possono includere contenuti di altre finestre, usate solo per il rendering dal vivo).
  - Ricerche di città non confermate nella pagina meteo.
- **Archiviati solo sul disco locale (`%LOCALAPPDATA%\TileWall`) — mai inviati allo sviluppatore:**
  - Layout della parete, gruppi, impostazioni, cestino dei riquadri rimossi, immagini locali e cache delle icone.
  - Informazioni sulle app installate, collegamenti di Start e desktop, percorsi di file e cartelle, immagine dell'account Windows e cronologia di installazione (per il gruppo **Appena adesso**); le cache di importazione possono includere il SID dell'account Windows corrente e percorsi locali.
  - Città meteo confermate manualmente, previsioni in cache e log locali (che possono contenere percorsi di file ed errori).

## 2. Attività di rete e servizi di terze parti

- **Nessun tracciamento:** TileWall non contiene pubblicità, analisi o telemetria e non invia dati a server dello sviluppatore.
- **Controllo aggiornamenti (disattivabile nelle Impostazioni):** Quando **Controlla automaticamente gli aggiornamenti** è attivo, l'edizione Microsoft Store interroga lo Store tramite Windows `StoreContext`; le edizioni non Store (EXE / Portatile) inviano una richiesta GET anonima senza cookie all'API di GitHub (`api.github.com/repos/GitRuozhi/TileWall/releases/latest`, solo `User-Agent: TileWall`), senza identificatori personali o del dispositivo e senza download né installazione automatici. L'indicatore di aggiornamento di sistema nella barra laterale legge solo lo stato locale di Windows Update.
- **Dati geografici e posizione:** TileWall **accetta esclusivamente informazioni geografiche o di posizione inserite o selezionate manualmente dall'utente e non rileva mai la posizione automaticamente** (nessun servizio di localizzazione Windows, nessuna geolocalizzazione IP). Solo dopo l'aggiunta e conferma manuale di un riquadro meteo, la città, il codice amministrativo o l'ID stazione scelto viene inviato al relativo fornitore meteo (Visual Crossing Weather, UApiPro o Deutscher Wetterdienst), che riceve il tuo indirizzo IP di connessione.
- **Accesso avviato dall'utente e componenti Microsoft:** Connessioni esterne avvengono quando apri un riquadro web o un percorso di rete. L'installer EXE scarica `.NET` e `Windows App Runtime` dai server ufficiali Microsoft solo se mancano dipendenze. Per i componenti Microsoft WinUI inclusi, consulta l'[informativa sulla raccolta dati WinUI](https://github.com/microsoft/microsoft-ui-xaml/blob/main/privacy.md).

## 3. Condivisione, conservazione ed eliminazione

- **Esportazione e condivisione:** I pacchetti parete (ZIP) esportati possono contenere percorsi di destinazione, URL e immagini personalizzate senza crittografia aggiuntiva; posizioni e cache meteo sono escluse automaticamente durante l'esportazione. Controlla pacchetti e log prima di condividerli.
- **Conservazione:** I dati locali sono salvati in `%LOCALAPPDATA%\TileWall` e mantenuti anche dopo la disinstallazione per consentire il ripristino in caso di reinstallazione o aggiornamento.
- **Eliminazione:** Usa il ripristino nelle Impostazioni oppure chiudi completamente TileWall ed elimina `%LOCALAPPDATA%\TileWall` per rimuovere tutti i dati locali. Eventuali copie esportate o condivise esternamente vanno gestite separatamente.
- **Contatti:** Email `ilygalley@outlook.com` · Pagina del progetto: https://github.com/GitRuozhi/TileWall · Ultimo aggiornamento: 2026-12-31
