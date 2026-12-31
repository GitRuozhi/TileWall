<p align="center">
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.en-US.md">English</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-CN.md">简体中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-TW.md">繁體中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ja-JP.md">日本語</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ko-KR.md">한국어</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.de-DE.md">Deutsch</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.fr-FR.md"><strong>Français</strong></a> ·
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

# Déclaration de confidentialité de TileWall

TileWall est un lanceur de vignettes gratuit et open source pour Windows fonctionnant localement sur votre appareil. Il ne nécessite ni compte ni connexion, ne contient aucune publicité ni télémétrie et ne transmet jamais vos données personnelles au développeur.

## 1. Données locales (mémoire uniquement / disque local uniquement)

- **Conservées uniquement en mémoire — jamais écrites sur le disque, journalisées ni téléversées :**
  - Textes et badges de notifications lus lorsque **Connecter les notifications système** est activé (lecture seule pendant que le mur est visible).
  - Contenu des vignettes dynamiques Windows lu lorsque **Effets dynamiques des vignettes Windows** est activé (lecture seule pendant que le mur est visible).
  - Captures temporaires d'arrière-plan utilisées par les effets de flou Acrylic (pouvant inclure le contenu d'autres fenêtres, uniquement pour le rendu en direct).
  - Recherches de ville non confirmées dans la page météo.
- **Stockées uniquement sur votre disque local (`%LOCALAPPDATA%\TileWall`) — jamais envoyées au développeur :**
  - Vos dispositions de mur, groupes, paramètres, corbeille de vignettes détachées, images locales et caches d'icônes.
  - Métadonnées des applications installées, raccourcis du menu Démarrer et du Bureau, chemins de fichiers et dossiers, photo de compte Windows et historique d'installation (pour le groupe **Tout juste**) ; les caches d'importation peuvent inclure votre SID de compte Windows et des chemins locaux.
  - Villes météo confirmées manuellement, prévisions en cache et journaux locaux (pouvant contenir des chemins de fichiers et des erreurs).

## 2. Activité réseau et services tiers

- **Aucun suivi :** TileWall ne contient aucune publicité, analyse ni télémétrie et n'envoie aucune donnée à un serveur du développeur.
- **Vérification des mises à jour (désactivable dans les Paramètres) :** Lorsque **Rechercher automatiquement les mises à jour** est activé, l'édition Microsoft Store interroge le Store via Windows `StoreContext` ; les éditions hors Store (EXE / Portable) envoient une requête GET anonyme sans cookie à l'API GitHub (`api.github.com/repos/GitRuozhi/TileWall/releases/latest`, uniquement `User-Agent: TileWall`), sans identifiant personnel ni d'appareil et sans téléchargement ni installation automatiques. L'indicateur de mise à jour système de la barre latérale lit uniquement l'état local de Windows Update.
- **Données géographiques et de localisation :** TileWall **n'accepte que les informations géographiques saisies ou sélectionnées manuellement par l'utilisateur et ne récupère jamais votre position automatiquement** (aucun service de localisation Windows, aucune géolocalisation par IP). Ce n'est qu'après l'ajout et la confirmation manuels d'une vignette météo que la ville, le code administratif ou l'identifiant de station est envoyé au fournisseur météo choisi (Visual Crossing Weather, UApiPro ou Deutscher Wetterdienst), qui reçoit votre adresse IP de connexion.
- **Accès initiés par l'utilisateur et composants Microsoft :** Des connexions externes ont lieu lorsque vous cliquez sur une vignette Web ou un chemin réseau. L'installateur EXE ne télécharge `.NET` et `Windows App Runtime` depuis Microsoft qu'en cas de dépendance manquante. Pour les composants Microsoft WinUI inclus, consultez l'[avis de collecte de données WinUI](https://github.com/microsoft/microsoft-ui-xaml/blob/main/privacy.md).

## 3. Partage, conservation et suppression

- **Exportation et partage :** Les paquets de mur (ZIP) exportés peuvent contenir des chemins cibles, des URL et des images personnalisées sans chiffrement supplémentaire ; les emplacements et caches météo sont automatiquement exclus à l'exportation. Vérifiez le contenu des paquets et journaux avant de les partager.
- **Conservation :** Les données locales restent dans `%LOCALAPPDATA%\TileWall` après la désinstallation afin de préserver votre configuration lors d'une réinstallation ou mise à niveau.
- **Suppression :** Utilisez la réinitialisation dans les Paramètres ou quittez complètement TileWall puis supprimez `%LOCALAPPDATA%\TileWall` pour effacer toutes les données locales. Les copies exportées ou partagées ailleurs doivent être gérées séparément.
- **Contact :** E-mail `ilygalley@outlook.com` · Page du projet : https://github.com/GitRuozhi/TileWall · Dernière mise à jour : 2026-12-31
