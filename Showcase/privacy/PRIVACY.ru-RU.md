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
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ru-RU.md"><strong>Русский</strong></a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.pl-PL.md">Polski</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.it-IT.md">Italiano</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.tr-TR.md">Türkçe</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.vi-VN.md">Tiếng Việt</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.id-ID.md">Bahasa Indonesia</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.th-TH.md">ไทย</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ms-MY.md">Bahasa Melayu</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.fil-PH.md">Filipino</a>
</p>

# Уведомление о конфиденциальности TileWall

TileWall — это бесплатный открытый лаунчер плиток для Windows, работающий локально на вашем устройстве. Он не требует учётной записи или входа, не содержит рекламы и телеметрии и никогда не отправляет ваши личные данные разработчику.

## 1. Локальные данные (только в памяти / только на локальном диске)

- **Хранятся только в оперативной памяти — никогда не записываются на диск, не логируются и не отправляются:**
  - Текст и значки уведомлений приложений при включении **Подключить системные уведомления** (только чтение, пока стена видима).
  - Содержимое встроенных живых плиток Windows при включённых **Живые эффекты плиток Windows** (только чтение, пока стена видима).
  - Временные снимки фона для эффектов размытия Acrylic (могут содержать элементы других окон и используются только для отрисовки в реальном времени).
  - Неподтверждённые поисковые запросы городов в окне погоды.
- **Хранятся только на локальном диске (`%LOCALAPPDATA%\TileWall`) — не передаются разработчику:**
  - Макеты стены, группы, настройки, корзина откреплённых плиток, локальные изображения и кэш значков.
  - Сведения об установленных приложениях, ярлыки меню «Пуск» и рабочего стола, пути к файлам и папкам, аватар учётной записи Windows и записи об установках (для группы **Только что**); кэш импорта может содержать SID текущей учётной записи Windows и локальные пути.
  - Вручную подтверждённые города погоды и кэш прогнозов, а также локальные журналы работы (могут содержать пути к файлам и ошибки).

## 2. Сетевая активность и сторонние сервисы

- **Без отслеживания и сбора данных:** В TileWall нет рекламы, аналитики и телеметрии; никакие данные не отправляются на серверы разработчика.
- **Проверка обновлений (отключается в настройках):** При включённой опции **Автоматически проверять обновления** версия из Microsoft Store запрашивает обновления через Windows `StoreContext`, а версии вне Store (EXE / портативная) отправляют анонимный GET-запрос без cookie к API GitHub (`api.github.com/repos/GitRuozhi/TileWall/releases/latest`, только `User-Agent: TileWall`) без передачи личных или аппаратных идентификаторов и без автоматической загрузки и установки. Индикатор обновлений системы в боковой панели читает только локальный статус Центра обновления Windows.
- **Географические данные и местоположение:** TileWall **принимает только географические данные, введённые или выбранные пользователем вручную, и никогда не определяет местоположение автоматически** (не использует службы геолокации Windows и определение по IP). Только после ручного добавления и подтверждения плитки погоды выбранный город, код региона или ID станции отправляется соответствующему поставщику погоды (Visual Crossing Weather, UApiPro или Deutscher Wetterdienst), который получает IP-адрес подключения.
- **Действия пользователя и компоненты Microsoft:** Внешние соединения выполняются при открытии веб-плиток или сетевых путей. Установщик EXE загружает `.NET` и `Windows App Runtime` с официальных серверов Microsoft только при отсутствии нужных компонентов. О встроенных компонентах Microsoft WinUI см. [уведомление о сборе данных WinUI](https://github.com/microsoft/microsoft-ui-xaml/blob/main/privacy.md).

## 3. Обмен, хранение и удаление

- **Экспорт и обмен:** Экспортированные пакеты стены (ZIP) могут содержать пути к объектам, URL и пользовательские изображения без дополнительного шифрования; места и кэш погоды при экспорте автоматически исключаются. Проверяйте содержимое пакетов и журналов перед отправкой другим лицам.
- **Хранение:** Локальные данные хранятся в `%LOCALAPPDATA%\TileWall` и сохраняются после удаления приложения для восстановления при повторной установке или обновлении.
- **Удаление:** Воспользуйтесь сбросом в настройках или полностью закройте TileWall и удалите папку `%LOCALAPPDATA%\TileWall`, чтобы стереть все локальные данные. Ранее экспортированные или переданные копии нужно удалять отдельно.
- **Контакты:** Эл. почта `ilygalley@outlook.com` · Страница проекта: https://github.com/GitRuozhi/TileWall · Обновлено: 2026-12-31
