<p align="center">
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.en-US.md">English</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-CN.md">简体中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-TW.md">繁體中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ja-JP.md">日本語</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ko-KR.md"><strong>한국어</strong></a> ·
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

# TileWall 개인정보 처리방침

TileWall은 기기에서 로컬로 실행되는 무료 오픈소스 Windows 데스크톱 타일 런처입니다. 회원가입이나 로그인이 필요 없으며 광고나 원격 분석(텔레메트리)이 없고, 개발자에게 개인정보를 업로드하지 않습니다.

## 1. 로컬 데이터 (메모리 전용 / 로컬 디스크 전용)

- **메모리에만 유지되며 디스크 저장·로그 기록·업로드를 하지 않는 데이터:**
  - **시스템 알림 연결**을 활성화한 경우 읽어오는 앱 알림 텍스트 및 배지(타일 월이 표시될 때만 읽기 전용으로 로드).
  - **Windows 타일 라이브 효과**가 켜져 있을 때 읽어오는 기본 라이브 타일 콘텐츠(타일 월이 표시될 때만 읽기 전용으로 로드).
  - 아크릴(Acrylic) 흐림 효과를 위해 일시적으로 캡처하는 배경 화면(다른 창 내용이 포함될 수 있으며 실시간 렌더링에만 사용).
  - 날씨 화면에서 확정하지 않은 도시 검색어.
- **로컬 디스크(`%LOCALAPPDATA%\TileWall`)에만 저장되며 개발자에게 전송되지 않는 데이터:**
  - 타일 월 레이아웃, 그룹, 설정, 고정 해제 휴지통, 로컬 사용자 지정 이미지 및 아이콘 캐시.
  - 타일 표시·가져오기·관리를 위해 읽는 설치된 앱 정보, 시작 메뉴 및 바탕 화면 바로 가기, 파일/폴더 경로, Windows 계정 사진 및 시스템 설치 기록(**방금** 그룹용). 가져오기 캐시에는 현재 Windows 계정 SID와 로컬 경로가 포함될 수 있습니다.
  - 사용자가 직접 확정해 저장한 날씨 도시와 예보 캐시, 그리고 로컬 실행 로그(파일 경로 및 오류 정보가 포함될 수 있음).

## 2. 네트워크 활동 및 제3자 서비스

- **수집·추적 없음:** 광고, 분석 또는 원격 분석 기능이 없으며 개발자 서버로 어떠한 데이터도 전송하지 않습니다.
- **업데이트 확인(설정에서 끌 수 있음):** **업데이트 자동 확인**이 켜져 있으면 Microsoft Store 버전은 Windows `StoreContext`를 통해 스토어 업데이트를 조회하고, 비스토어 버전(EXE / 포터블)은 쿠키 없는 익명 읽기 전용 GET 요청을 GitHub API(`api.github.com/repos/GitRuozhi/TileWall/releases/latest`, `User-Agent: TileWall`만 포함)로 보냅니다. 개인·기기 식별자는 전송하지 않으며 자동 다운로드나 설치를 수행하지 않습니다. 사이드바 시스템 업데이트 표시는 로컬 Windows Update 상태만 읽습니다.
- **지리 및 위치 정보:** TileWall은 **사용자가 직접 입력하거나 수동 선택한 지리·위치 정보만 사용하며, 위치를 자동으로 수집하지 않습니다**(Windows 위치 서비스 미사용, IP 기반 위치 추정 안 함). 날씨 타일을 직접 추가하고 확정한 경우에만 선택한 도시·행정 코드·관측소 ID를 해당 날씨 제공자(Visual Crossing Weather, UApiPro 또는 Deutscher Wetterdienst)로 전송하며, 이때 연결 IP 주소가 전달됩니다.
- **사용자 실행 연결 및 Microsoft 구성 요소:** 웹 타일이나 네트워크 경로를 클릭할 때만 해당 주소에 연결됩니다. EXE 설치 프로그램은 필수 런타임이 없을 때만 Microsoft 공식 서버에서 `.NET` 및 `Windows App Runtime`을 다운로드합니다. 포함된 Microsoft WinUI 구성 요소는 [WinUI 데이터 수집 고지](https://github.com/microsoft/microsoft-ui-xaml/blob/main/privacy.md)를 참조하세요.

## 3. 공유, 보관 및 삭제

- **내보내기 및 공유:** 내보낸 월 패키지(ZIP)에는 대상 경로, URL 및 사용자 지정 이미지가 별도 암호화 없이 포함될 수 있습니다(날씨 위치 및 날씨 캐시는 자동 제외). 공유 전에 패키지 및 로그 내용을 확인하세요.
- **보관:** 로컬 데이터는 `%LOCALAPPDATA%\TileWall`에 저장되며, 재설치나 업그레이드 시 복원할 수 있도록 제거 후에도 유지됩니다.
- **삭제:** 설정에서 초기화하거나 TileWall을 완전히 종료한 뒤 `%LOCALAPPDATA%\TileWall` 폴더를 삭제하면 모든 로컬 데이터를 지울 수 있습니다. 별도로 내보내거나 외부에 공유한 사본은 직접 관리해야 합니다.
- **문의:** 이메일 `ilygalley@outlook.com` · 프로젝트 페이지: https://github.com/GitRuozhi/TileWall · 최종 업데이트: 2026-12-31
