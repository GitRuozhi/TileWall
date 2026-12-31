<p align="center">
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.en-US.md">English</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-CN.md">简体中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-TW.md">繁體中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ja-JP.md">日本語</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ko-KR.md">한국어</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.de-DE.md">Deutsch</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.fr-FR.md">Français</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.es-ES.md"><strong>Español</strong></a> ·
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

# Aviso de privacidad de TileWall

TileWall es un lanzador de iconos gratuitos y de código abierto para Windows que funciona localmente en tu dispositivo. No requiere cuenta ni inicio de sesión, no incluye anuncios ni telemetría y nunca envía tus datos personales al desarrollador.

## 1. Datos locales (solo en memoria vs. solo en disco local)

- **Solo en memoria — nunca se escriben en disco, ni en registros ni se suben:**
  - Textos y distintivos de notificaciones leídos al activar **Conectar notificaciones del sistema** (solo lectura mientras el muro está visible).
  - Contenido nativo de iconos dinámicos de Windows leído al activar **Efectos dinámicos de iconos de Windows** (solo lectura mientras el muro está visible).
  - Capturas temporales de fondo para los efectos de desenfoque Acrylic (pueden incluir contenido de otras ventanas y se usan solo para el renderizado en vivo).
  - Búsquedas de ciudades no confirmadas en la página del clima.
- **Guardados únicamente en tu disco local (`%LOCALAPPDATA%\TileWall`) — nunca enviados al desarrollador:**
  - Diseños de muro, grupos, ajustes, papelera de elementos desanclados, imágenes locales y cachés de iconos.
  - Información de aplicaciones instaladas, accesos directos del menú Inicio y del escritorio, rutas de archivos y carpetas, imagen de cuenta de Windows e historial de instalación (para el grupo **Ahora mismo**); las cachés de importación pueden incluir el SID de tu cuenta de Windows y rutas locales.
  - Ciudades del clima confirmadas manualmente, pronósticos en caché y registros locales (pueden incluir rutas de archivos y errores).

## 2. Actividad de red y servicios de terceros

- **Sin rastreo ni recopilación:** TileWall no tiene anuncios, analítica ni telemetría y no envía datos a servidores del desarrollador.
- **Comprobación de actualizaciones (desactivable en Configuración):** Con **Buscar actualizaciones automáticamente** activado, la edición de Microsoft Store consulta la Store mediante Windows `StoreContext`; las ediciones fuera de Store (EXE / Portable) envían una solicitud GET anónima sin cookies a la API de GitHub (`api.github.com/repos/GitRuozhi/TileWall/releases/latest`, solo `User-Agent: TileWall`), sin identificadores personales ni de dispositivo y sin descargar ni instalar automáticamente. El indicador de actualización del sistema en la barra lateral solo lee el estado local de Windows Update.
- **Información geográfica y de ubicación:** TileWall **solo acepta información geográfica o de ubicación que introduzcas o selecciones manualmente y nunca obtiene tu ubicación de forma automática** (no usa los servicios de ubicación de Windows ni geolocalización por IP). Solo cuando añades y confirmas manualmente un icono del clima se envía la ciudad, el código administrativo o el ID de estación al proveedor elegido (Visual Crossing Weather, UApiPro o Deutscher Wetterdienst), que recibe tu dirección IP de conexión.
- **Acceso iniciado por el usuario y componentes de Microsoft:** Se realizan conexiones externas al abrir un icono web o una ruta de red. El instalador EXE solo descarga `.NET` y `Windows App Runtime` desde Microsoft cuando faltan dependencias. Para los componentes de Microsoft WinUI incluidos, consulta el [aviso de recopilación de datos de WinUI](https://github.com/microsoft/microsoft-ui-xaml/blob/main/privacy.md).

## 3. Uso compartido, conservación y eliminación

- **Exportación y uso compartido:** Los paquetes de muro (ZIP) que exportes pueden incluir rutas de destino, URL e imágenes personalizadas sin cifrado adicional; las ubicaciones y cachés del clima se excluyen automáticamente al exportar. Revisa los paquetes y registros antes de compartirlos.
- **Conservación:** Los datos locales permanecen en `%LOCALAPPDATA%\TileWall` tras desinstalar para conservar tu configuración en futuras reinstalaciones o actualizaciones.
- **Eliminación:** Usa el restablecimiento en Configuración o cierra TileWall por completo y elimina `%LOCALAPPDATA%\TileWall` para borrar todos los datos locales. Las copias exportadas o compartidas externamente deben gestionarse por separado.
- **Contacto:** Correo `ilygalley@outlook.com` · Página del proyecto: https://github.com/GitRuozhi/TileWall · Última actualización: 2026-12-31
