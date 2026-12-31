<p align="center">
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.en-US.md">English</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-CN.md">简体中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-TW.md">繁體中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ja-JP.md">日本語</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ko-KR.md">한국어</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.de-DE.md">Deutsch</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.fr-FR.md">Français</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.es-ES.md">Español</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.pt-BR.md"><strong>Português (Brasil)</strong></a><br>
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

# Aviso de Privacidade do TileWall

O TileWall é um inicializador de blocos gratuito e de código aberto para Windows que funciona localmente no seu dispositivo. Não exige conta nem login, não contém anúncios nem telemetria e nunca envia seus dados pessoais ao desenvolvedor.

## 1. Dados locais (apenas na memória vs. apenas no disco local)

- **Mantidos apenas na memória — nunca gravados em disco, em logs ou enviados:**
  - Textos e selos de notificações lidos quando você ativa **Conectar notificações do sistema** (somente leitura enquanto o mural está visível).
  - Conteúdo nativo de blocos dinâmicos do Windows lido quando **Efeitos dinâmicos dos blocos do Windows** está ativado (somente leitura enquanto o mural está visível).
  - Capturas temporárias de fundo usadas pelos efeitos de desfoque Acrylic (podem incluir conteúdo de outras janelas, usadas apenas na renderização ao vivo).
  - Pesquisas de cidade não confirmadas na página de clima.
- **Armazenados apenas no disco local (`%LOCALAPPDATA%\TileWall`) — nunca enviados ao desenvolvedor:**
  - Layouts do mural, grupos, configurações, lixeira de itens desafixados, imagens locais e caches de ícones.
  - Informações de aplicativos instalados, atalhos do menu Iniciar e da Área de Trabalho, caminhos de arquivos e pastas, foto da conta do Windows e histórico de instalação (para o grupo **Agora há pouco**); os caches de importação podem incluir o SID da sua conta Windows e caminhos locais.
  - Cidades de clima confirmadas manualmente, previsões em cache e logs locais (que podem conter caminhos de arquivos e erros).

## 2. Atividade de rede e serviços de terceiros

- **Sem rastreamento ou coleta:** O TileWall não possui anúncios, análises ou telemetria e não envia dados a nenhum servidor do desenvolvedor.
- **Verificação de atualizações (pode ser desativada nas Configurações):** Quando **Verificar automaticamente se há atualizações** está ativado, a edição da Microsoft Store consulta a Store via Windows `StoreContext`; as edições fora da Store (EXE / Portátil) enviam uma requisição GET anônima e sem cookies para a API do GitHub (`api.github.com/repos/GitRuozhi/TileWall/releases/latest`, apenas `User-Agent: TileWall`), sem identificadores pessoais ou de dispositivo e sem download ou instalação automáticos. O indicador de atualização do sistema na barra lateral lê apenas o status local do Windows Update.
- **Informações geográficas e de localização:** O TileWall **aceita apenas informações geográficas ou de localização inseridas ou selecionadas manualmente pelo usuário e nunca obtém sua localização automaticamente** (não usa serviços de localização do Windows nem geolocalização por IP). Somente quando você adiciona e confirma manualmente um bloco de clima, a cidade, código administrativo ou ID da estação escolhida é enviado ao provedor selecionado (Visual Crossing Weather, UApiPro ou Deutscher Wetterdienst), que recebe o endereço IP da conexão.
- **Acesso iniciado pelo usuário e componentes da Microsoft:** Conexões externas ocorrem quando você clica em um bloco da web ou caminho de rede. O instalador EXE baixa `.NET` e `Windows App Runtime` diretamente da Microsoft somente quando faltam dependências. Para os componentes Microsoft WinUI incluídos, consulte o [aviso de coleta de dados do WinUI](https://github.com/microsoft/microsoft-ui-xaml/blob/main/privacy.md).

## 3. Compartilhamento, retenção e exclusão

- **Exportação e compartilhamento:** Pacotes de mural (ZIP) exportados podem conter caminhos de destino, URLs e imagens personalizadas sem criptografia adicional; locais e caches de clima são excluídos automaticamente na exportação. Revise pacotes e logs antes de compartilhá-los.
- **Retenção:** Os dados locais ficam em `%LOCALAPPDATA%\TileWall` e são mantidos após a desinstalação para preservar sua configuração em reinstalações ou atualizações.
- **Exclusão:** Use a redefinição nas Configurações ou encerre o TileWall completamente e exclua `%LOCALAPPDATA%\TileWall` para apagar todos os dados locais. Cópias exportadas ou compartilhadas externamente devem ser gerenciadas separadamente.
- **Contato:** E-mail `ilygalley@outlook.com` · Página do projeto: https://github.com/GitRuozhi/TileWall · Última atualização: 2026-12-31
