<p align="center">
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.en-US.md">English</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-CN.md">简体中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-TW.md">繁體中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ja-JP.md"><strong>日本語</strong></a> ·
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

# TileWall プライバシー通知

TileWall はデバイス上でローカル動作する無料・オープンソースの Windows デスクトップランチャーです。アカウント登録やログインは不要で、広告やテレメトリを含まず、個人データを開発者へ送信することはありません。

## 1. ローカルデータ（メモリのみ保持 / ローカルディスクのみ保存）

- **メモリ上のみで保持し、ディスクへの書き込み・ログ記録・アップロードを一切行わないデータ：**
  - **システム通知を連携**を有効にした際に読み取る通知テキストとバッジ（ウォール表示中のみ読み取り専用で取得）。
  - **Windows タイルのライブ効果**が有効な際に読み取るネイティブライブタイル内容（ウォール表示中のみ読み取り専用で取得）。
  - アクリル（Acrylic）ぼかし効果のために一時取得する背景画面キャプチャ（他ウィンドウの内容を含む場合があり、リアルタイム描画にのみ使用）。
  - 天気画面で未確定の都市検索入力。
- **ローカルディスク（`%LOCALAPPDATA%\TileWall`）のみに保存し、開発者へ送信しないデータ：**
  - ウォールのレイアウト、グループ、設定、ピン留め解除済みごみ箱、ローカルカスタム画像、アイコンキャッシュ。
  - タイルの表示・インポート・管理のために読み取るアプリ情報、スタートメニューやデスクトップのショートカット、ファイル／フォルダパス、Windows アカウント画像、インストール履歴（**たった今**グループ用）。インポートキャッシュには現在の Windows アカウント SID とローカルパスが含まれる場合があります。
  - 手動で確定した天気の都市設定と予報キャッシュ、およびローカル実行ログ（ファイルパスやエラー詳細を含む場合があります）。

## 2. ネットワーク通信と外部サービス

- **追跡・収集なし：** 広告・解析・テレメトリは一切なく、開発者サーバーへデータを送信しません。
- **更新確認（設定でオフ可能）：** **更新プログラムを自動で確認する**が有効な場合、Microsoft Store 版は Windows の `StoreContext` 経由で Store の更新を確認します。非 Store 版（EXE / ポータブル版）は GitHub API（`api.github.com/repos/GitRuozhi/TileWall/releases/latest`）へ Cookie なしの匿名 GET リクエスト（`User-Agent: TileWall` のみ）を送信し、個人・端末識別子は送信せず、自動ダウンロードやインストールも行いません。サイドバーのシステム更新バッジはローカルの Windows Update 状態のみを読み取ります。
- **地理・位置情報：** TileWall は**ユーザーが自ら入力または手動選択した地理・位置情報のみを受け取り、位置情報を自動取得することは一切ありません**（Windows 位置情報サービスや IP による位置推定は使用しません）。天気タイルを手動追加・確定した場合に限り、選択した都市・地域コード・観測所 ID を対象プロバイダー（Visual Crossing Weather、UApiPro、Deutscher Wetterdienst）へ送信し、接続元 IP アドレスが相手先に通知されます。
- **ユーザー操作によるアクセスと Microsoft コンポーネント：** Web タイルやネットワークパスをクリックした際にのみ該当先へ接続します。EXE インストーラーは不足時に限り Microsoft 公式から `.NET` と `Windows App Runtime` をダウンロードします。同梱の Microsoft WinUI コンポーネントについては [WinUI データ収集通知](https://github.com/microsoft/microsoft-ui-xaml/blob/main/privacy.md) を参照してください。

## 3. 共有・保持・削除

- **エクスポートと共有：** エクスポートしたウォールパッケージ（ZIP）にはターゲットパス、URL、カスタム画像が含まれる場合があり、追加の暗号化は行われません（天気の位置情報とキャッシュは自動除外されます）。パッケージやログを共有する前に内容をご確認ください。
- **保持：** ローカルデータは `%LOCALAPPDATA%\TileWall` に保存され、再インストールやアップグレード時の復元のためアンインストール後も保持されます。
- **完全削除：** 設定からリセットするか、TileWall を完全に終了したうえで `%LOCALAPPDATA%\TileWall` フォルダを削除すると全ローカルデータを消去できます。別途エクスポート・共有したコピーは各自で管理してください。
- **お問い合わせ：** メール `ilygalley@outlook.com` · プロジェクトページ：https://github.com/GitRuozhi/TileWall · 最終更新：2026-12-31
