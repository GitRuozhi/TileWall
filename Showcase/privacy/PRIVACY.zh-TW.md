<p align="center">
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.en-US.md">English</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-CN.md">简体中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-TW.md"><strong>繁體中文</strong></a> ·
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

# TileWall 隱私權聲明

TileWall 是在本機執行的免費開源 Windows 桌面啟動牆應用程式，無需註冊或登入，不含廣告與遙測，絕不向開發者上傳任何個人資料。

## 一、本機資料（僅駐留記憶體 / 僅存於本機硬碟）

- **以下資料僅駐留於記憶體，絕不寫入磁碟、不寫入日誌、不上傳：**
  - 主動開啟「接入系統通知」後讀取的本機應用程式通知文字與徽章（僅在牆面顯示時唯讀載入）。
  - 啟用「Windows 動態磚動態效果」後讀取的本機動態磚內容（僅在牆面顯示時唯讀載入）。
  - 部分壓克力（Acrylic）毛玻璃效果暫時擷取的背景畫面（可能包含其他視窗內容，僅供即時彩現）。
  - 天氣頁面中尚未確認的城市搜尋輸入。
- **以下資料僅儲存於本機硬碟（`%LOCALAPPDATA%\TileWall`），不上傳給開發者：**
  - 你的牆面配置、群組、設定、取消釘選資源回收筒、本機自訂圖片與圖示快取。
  - 為顯示、匯入與管理動態磚而讀取的本機應用程式資訊、開始功能表與桌面捷徑、檔案與資料夾路徑、Windows 帳戶頭像及系統安裝紀錄（用於「剛剛」群組）；匯入快取可能包含目前 Windows 帳戶識別碼（SID）與本機路徑。
  - 你手動確認儲存的天氣城市與天氣結果快取，以及本機執行日誌（可能包含檔案路徑與錯誤資訊）。

## 二、網路行為與第三方服務

- **不收集、不追蹤：** TileWall 不含廣告、分析或遙測，不向開發者伺服器傳送任何資料。
- **檢查更新（可在設定中關閉）：** 開啟「自動檢查更新」時，商店版透過 Microsoft Store 系統介面查詢更新；非商店版（EXE / 可攜版）向 GitHub 官方介面（`api.github.com/repos/GitRuozhi/TileWall/releases/latest`）發出無 Cookie 的匿名唯讀 GET 請求（僅攜帶 `User-Agent: TileWall`，不上傳個人或裝置識別碼，僅在有新版時提示，不自動下載安裝）。側邊欄系統更新紅點僅讀取本機 Windows Update 狀態。
- **地理與位置資訊：** TileWall **只接受使用者親自填寫或手動選擇的地理與位置資訊，絕不自動取得位置**（不呼叫 Windows 定位服務，不透過 IP 推斷位置）。僅當你手動新增並確認天氣動態磚後，才會將所選城市、行政區劃碼或氣象站 ID 傳送至對應天氣服務商（Visual Crossing Weather、UApiPro 或 Deutscher Wetterdienst），對方會收到正常連線的 IP 位址。
- **主動存取與微軟元件：** 僅當你主動點擊網頁動態磚或網路路徑時才會連線至對應位址；EXE 安裝程式僅在缺少執行階段時從微軟官方下載 `.NET` 與 `Windows App Runtime`；隨附的微軟 WinUI 元件資料處理請參閱 [WinUI 資料收集聲明](https://github.com/microsoft/microsoft-ui-xaml/blob/main/privacy.md)。

## 三、分享、保留與刪除

- **匯出與分享：** 你主動匯出的牆包（ZIP）可能包含動態磚目標路徑、網址與自訂圖片，且不附帶額外加密；匯出時會自動剔除天氣位置與天氣快取資料。分享牆包或日誌檔案前，請先自行檢查內容。
- **資料保留：** 本機資料預設儲存於 `%LOCALAPPDATA%\TileWall`，解除安裝後仍會保留以便重新安裝或升級還原。
- **徹底刪除：** 你可以在設定中執行重設，或完全結束 TileWall 後直接刪除 `%LOCALAPPDATA%\TileWall` 資料夾以清除全部本機資料；另行匯出或分享給外部的副本須自行管理。
- **聯絡方式：** 信箱 `ilygalley@outlook.com` · 專案首頁：https://github.com/GitRuozhi/TileWall · 更新日期：2026-12-31
