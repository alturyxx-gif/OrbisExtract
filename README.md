<div align="center">

<img src="docs/assets/icon.png" alt="OrbisExtract logo" width="128" />

# OrbisExtract

[![Release](https://img.shields.io/github/v/release/flugeru/OrbisExtract)](https://github.com/flugeru/OrbisExtract/releases/latest)

</div>

**[English](#english)** · **[Português (Brasil)](#português-brasil)**

## English

OrbisExtract is an open-source PS4 PKG extractor for Windows, Linux and Android, built with C#/.NET and Avalonia.

[Website](https://flugeru.github.io/OrbisExtract/en.html) · [Support](https://flugeru.github.io/OrbisExtract/support-en.html) · [Privacy](https://flugeru.github.io/OrbisExtract/privacy-policy-en.html) · [Terms](https://flugeru.github.io/OrbisExtract/terms-en.html)

### Features

- Extract compatible PS4 game dumps without modifying the original PKGs.
- Extract multiple games in parallel and apply compatible updates in version order.
- Preview game artwork, title and version.
- Pause or cancel extraction, with progress, logs and local history.
- Offline extraction and English/Portuguese interface.
- Remote PKGs over HTTPS range requests and fast extraction from Android document providers (SAF/RSAF), with bounded memory, crash-safe resume and repair. See [docs/REMOTE_EXTRACTION.md](docs/REMOTE_EXTRACTION.md).

### Downloads

[Latest release](https://github.com/flugeru/OrbisExtract/releases/latest) · [All releases](https://github.com/flugeru/OrbisExtract/releases) · [Test builds](https://github.com/flugeru/OrbisExtract/actions/workflows/android-apk.yml)

| Platform | Format |
|---|---|
| Windows x64 | Installer / portable |
| Linux x64 | AppImage |
| Android 7.0+ | APK |

### Usage

Select your game PKGs, choose an output folder and start extraction. To apply updates, select the base game and its updates together. Binary delta updates are not supported. Use compatible dumps of your own games.

### Extraction demo: Gravity Rush 2

Base game `CUSA03694` + update `1.11` — 26 GB, 65 files, 1 min 58 s in the tested Windows run.

![Gravity Rush 2 extraction](docs/assets/screenshots/en/gravity-rush-2-completed.png)

<details>
<summary>More screenshots</summary>

![Package selection](docs/assets/screenshots/en/gravity-rush-2-ready.png)
![Extraction](docs/assets/screenshots/en/gravity-rush-2-extracting.png)
![Applying update](docs/assets/screenshots/en/gravity-rush-2-applying-update.png)

</details>

Tested with [GRport](https://github.com/qnfn/GRport) (Gravity Rush 2) and the God of War III port.

### Building

Use .NET SDK 8 for desktop/tests; Android requires .NET SDK 10, the `android` workload, Java 17 and Android SDK 36.

Build and test:

```sh
dotnet restore OrbisExtract.sln
dotnet build OrbisExtract.sln -c Release
dotnet test OrbisExtract.sln -c Release --no-restore
python tests/check_android_updates.py
```

| Output | Command |
|---|---|
| Windows | `powershell -ExecutionPolicy Bypass -File scripts/publish-windows.ps1` |
| Windows installer, after publishing | Run `powershell -ExecutionPolicy Bypass -File packaging/windows/generate-wizard-image.ps1`, then `ISCC packaging\windows\orbisextract.iss` (Inno Setup 6). |
| Linux | `bash scripts/publish-linux.sh` |
| AppImage, after publishing Linux | `bash scripts/build-appimage.sh` — requires `appimagetool` |
| Local Android build | `bash scripts/publish-android.sh` |

## Português (Brasil)

OrbisExtract é um extrator de PKGs de PS4 de código aberto para Windows, Linux e Android, desenvolvido em C#/.NET com Avalonia.

[Site](https://flugeru.github.io/OrbisExtract/) · [Suporte](https://flugeru.github.io/OrbisExtract/support.html) · [Privacidade](https://flugeru.github.io/OrbisExtract/privacy-policy.html) · [Termos](https://flugeru.github.io/OrbisExtract/terms.html)

### Funcionalidades

- Extração de dumps compatíveis de PS4 sem modificar os PKGs originais.
- Extração de vários jogos em paralelo e aplicação de updates compatíveis em ordem de versão.
- Prévia da capa, título e versão do jogo.
- Pausa, cancelamento, progresso, log e histórico local.
- Extração offline e interface em português e inglês.

### Downloads

[Última versão](https://github.com/flugeru/OrbisExtract/releases/latest) · [Todas as versões](https://github.com/flugeru/OrbisExtract/releases) · [Builds de teste](https://github.com/flugeru/OrbisExtract/actions/workflows/android-apk.yml)

| Plataforma | Formato |
|---|---|
| Windows x64 | Instalador / portátil |
| Linux x64 | AppImage |
| Android 7.0+ | APK |

### Como usar

Selecione os PKGs, escolha a pasta de destino e inicie a extração. Para aplicar updates, selecione o jogo base e suas atualizações juntos. Updates delta binários não são suportados. Use dumps compatíveis dos seus próprios jogos.

### Demonstração: Gravity Rush 2

Jogo base `CUSA03694` + update `1.11` — 26 GB, 65 arquivos, 1 min 58 s no teste realizado no Windows.

Confira as [capturas da extração](#extraction-demo-gravity-rush-2). Testado com [GRport](https://github.com/qnfn/GRport) (Gravity Rush 2) e o port de God of War III.

### Compilar

Implementação em **C#/.NET**, com Avalonia para a interface e OpenOrbis/LibOrbisPkg para leitura dos pacotes.

Desktop e testes: **.NET SDK 8**. Android: **.NET SDK 10**, workload `android`, Java 17 e Android SDK 36.

```sh
dotnet restore OrbisExtract.sln
dotnet build OrbisExtract.sln -c Release
dotnet test OrbisExtract.sln -c Release --no-restore
python tests/check_android_updates.py
```

| Saída | Comando |
|---|---|
| Windows | `powershell -ExecutionPolicy Bypass -File scripts/publish-windows.ps1` |
| Instalador, após publicar Windows | Execute `powershell -ExecutionPolicy Bypass -File packaging/windows/generate-wizard-image.ps1`, depois `ISCC packaging\windows\orbisextract.iss` (Inno Setup 6). |
| Linux | `bash scripts/publish-linux.sh` |
| AppImage, após publicar Linux | `bash scripts/build-appimage.sh` — requer `appimagetool` |
| Android local | `bash scripts/publish-android.sh` |

## VirusTotal — 1.0.5

| Official download | Report |
|---|---|
| Windows x64 installer (`.exe`) | [View report](https://www.virustotal.com/gui/file/94b6f166d2c0c149b89329e38a460dfe00d2145aa7ecdb261191cdec540c99f4) |
| Windows x64 portable (`.zip`) | [View report](https://www.virustotal.com/gui/file/6f9f912d6c954bc14889597c4d38d1db73a3d50c008825f353a08d9ac3f7e3c4) |
| Linux x64 (`.AppImage`) | [View report](https://www.virustotal.com/gui/file/2c22cf4abe4ae947e8f1d9bbc12a295fc52433dc8d73e7155e5808dca85afa77) |
| Android (`.apk`) | [View report](https://www.virustotal.com/gui/file/57a954f70647d69031d938d49129ac6de9f932d45cf10787bdcad0ae5be45b87) |

Reports correspond to the [1.0.5 release assets](https://github.com/flugeru/OrbisExtract/releases/tag/1.0.5). / Relatórios referentes aos arquivos da versão 1.0.5.

## Credits / Créditos

- [OpenOrbis/LibOrbisPkg](https://github.com/OpenOrbis/LibOrbisPkg): package-reading library, included with local changes in `vendor/LibOrbisPkg/`, LGPL-3.0.
- [Avalonia UI](https://avaloniaui.net): cross-platform UI, MIT.

[Third-party notices / Avisos de terceiros](THIRD-PARTY-NOTICES.md) · [Project license: GPL-3.0-only](LICENSE) · [Prior MIT notice](PRIOR-MIT-LICENSE-NOTICE.md)

[Contributing / Como contribuir](CONTRIBUTING.md) · [Security / Segurança](SECURITY.md)
