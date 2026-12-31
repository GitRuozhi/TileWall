<p align="center">
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.en-US.md">English</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-CN.md"><strong>简体中文</strong></a> ·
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
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.fil-PH.md">Filipino</a>
</p>

# TileWall 隐私声明

TileWall 是本机运行的免费开源 Windows 桌面启动墙应用，无需注册或登录，不含广告与遥测，不会向开发者上传任何个人数据。

## 一、本机数据（仅驻留内存 / 仅存本机硬盘）

- **以下数据仅驻留内存，绝不写入磁盘、不写日志、不上传：**
  - 主动开启「接入系统通知」后读取的本机应用通知文本与角标（仅墙面可见时只读加载）。
  - 启用「Windows 磁贴动态效果」后读取的本机动态磁贴内容（仅墙面可见时只读加载）。
  - 部分亚克力（Acrylic）毛玻璃效果临时截取的背景画面（可能包含其他窗口内容，仅用于实时渲染）。
  - 天气页面中未确认的城市搜索输入。
- **以下数据仅保存在本机硬盘（`%LOCALAPPDATA%\TileWall`），不上传给开发者：**
  - 你的墙面布局、分组、设置、取消固定回收站、本地自定义图片与图标缓存。
  - 为展示、导入与管理磁贴而读取的本机应用信息、开始菜单与桌面快捷方式、文件与文件夹路径、Windows 账户头像及系统安装记录（用于「刚刚」分组）；导入缓存可能包含当前 Windows 账户标识（SID）与本地路径。
  - 你手动确认保存的天气城市与天气结果缓存，以及本地运行日志（日志可能包含文件路径与错误信息）。

## 二、联网行为与第三方服务

- **不收集、不追踪：** TileWall 不含广告、分析或遥测，不向开发者服务器发送任何信息。
- **检查更新（可在设置中关闭）：** 开启「自动检查更新」时，商店版通过 Microsoft Store 系统接口查询更新；非商店版（EXE / 便携版）向 GitHub 官方接口（`api.github.com/repos/GitRuozhi/TileWall/releases/latest`）发起无 Cookie 的匿名只读 GET 请求（仅携带 `User-Agent: TileWall`，不上传个人或设备标识，仅在有新版时提示，不自动下载安装）。侧边栏「系统更新」红点仅读取本机 Windows Update 状态。
- **地理与位置信息：** TileWall **只接受用户亲自填写或手动选择的地理和位置信息，绝不自动获取位置**（不调用 Windows 定位服务，不通过 IP 推断位置）。仅当你手动添加并确认天气磁贴后，才会将所选城市、行政区划码或气象站 ID 发送至对应天气服务商（Visual Crossing Weather、UApiPro 或 Deutscher Wetterdienst），对方会收到正常网络连接的 IP 地址。
- **主动访问与微软组件：** 仅当你主动点击网页磁贴或网络路径时会访问对应地址；EXE 安装器仅在缺少运行库时从微软官方下载 `.NET` 与 `Windows App Runtime`；随附的微软 WinUI 组件数据处理参见 [WinUI 数据收集声明](https://github.com/microsoft/microsoft-ui-xaml/blob/main/privacy.md)。

## 三、分享、保留与删除

- **导出与分享：** 你主动导出的墙包（ZIP）可能包含磁贴目标路径、网址与自定义图片，且不附带额外加密；导出时会自动剔除天气位置与天气缓存数据。分享墙包或日志文件前，请自行检查内容。
- **数据保留：** 本地数据默认保存在 `%LOCALAPPDATA%\TileWall`，卸载应用后会保留以便重装或升级恢复。
- **彻底删除：** 你可以在应用设置中执行重置，或完全退出 TileWall 后直接删除 `%LOCALAPPDATA%\TileWall` 目录即可清空全部本地数据；你另行导出或分享给外部的副本需自行管理。
- **联系方式：** 邮箱 `ilygalley@outlook.com` · 项目主页：https://github.com/GitRuozhi/TileWall · 更新日期：2026-12-31
