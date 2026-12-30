<div align="center">
  <img src="assets/orion-logo.svg" alt="Orion Store for PC logo" width="112" height="112" />

  <h1>Orion Store for PC</h1>
  <p><strong>One Store. Multiple Platforms. Built for Windows.</strong></p>
  <p>A native Windows desktop client for <strong>Orion Store</strong>, engineered with C#, .NET, WinUI 3, and the Windows App SDK.</p>

  <p>
    <a href="#prerequisites"><img src="https://img.shields.io/badge/Platform-Windows%2010%20%7C%2011-0078D4?style=for-the-badge&logo=windows&logoColor=white" alt="Windows 10 and 11" /></a>
    <a href="#running-the-unit-tests"><img src="https://img.shields.io/badge/Tests-85%20Passed-238636?style=for-the-badge&logo=dotnet&logoColor=white" alt="85 tests passed" /></a>
    <a href="#license--credits"><img src="https://img.shields.io/badge/License-GPL--3.0-C9A227?style=for-the-badge" alt="GPL 3.0 license" /></a>
  </p>
  <p>
    <a href="https://github.com/RookieEnough/Orion-Store">Android upstream</a> ·
    <a href="#build-test--run">Build instructions</a> ·
    <a href="#publishing--packaging">Packaging</a> ·
    <a href="#license--credits">Credits</a>
  </p>
</div>

---

## At a glance

| | |
|---|---|
| **Application** | Native Windows desktop client for Orion Store |
| **Technology** | C#, .NET, WinUI 3, Windows App SDK 1.6 |
| **Supported platforms** | Windows 10 and Windows 11, x64 / ARM64 |
| **Catalog** | Transparent public catalog with multi-source release resolution |
| **Security** | Authenticode inspection, SHA-256 verification, safe ZIP extraction, protected credentials |
| **Privacy** | No analytics, advertising SDKs, or tracking cookies |
| **Tests** | 85 automated tests (as reported by the project) |

> **What is Orion Store for PC?**  
> Orion Store for PC brings the Orion Store catalog to Windows in a native desktop experience. Browse applications across platforms, identify Windows-compatible releases, and use clear installation paths backed by security checks.

---

## Contents

- [Highlights & features](#highlights--features)
- [Security & privacy](#security--privacy)
- [Project architecture](#project-architecture)
- [Prerequisites](#prerequisites)
- [Build, test & run](#build-test--run)
- [Publishing & packaging](#publishing--packaging)
- [Porting decisions from Android](#porting-decisions-from-android)
- [License & credits](#license--credits)

---

## Highlights & features

### Native Windows Fluent Design

- Built for desktop with **WinUI 3** and **Windows App SDK 1.6**.
- Uses Windows 11-inspired Fluent Design, including **Mica**, a responsive `NavigationView`, a custom title bar, light/dark theme switching, and keyboard navigation.

### Cross-platform catalog, Windows-focused installation

Browse catalog entries for **Windows (default), Android, Linux, macOS,** or **All**.

When a non-Windows platform is selected:

- Download and Install actions are replaced with a **Not available on Windows** notice.
- Users can follow safe external links such as **View on GitHub**, **View on GitLab**, or **Official Site**, or copy the project link.
- The service layer independently validates platform compatibility. `DownloadManager` and `WindowsInstallerService` reject non-Windows assets even if the UI checks are bypassed.

### Smart installation tiers

| Tier | Resolution method | User experience |
|---|---|---|
| **A — Direct release** | Resolves GitHub repository releases and identifies Windows assets such as `.exe`, `.msi`, `.msix`, and `.zip`. | Direct installation when a suitable release asset is available. |
| **B — Direct file URL** | Handles direct binary URLs. | Downloads with checksum verification. |
| **C — Official website** | Used for web portals or repository mirrors without suitable binary releases. | Opens the official download page; does not scrape or guess download URLs. |

**Architecture selection:** Orion detects the machine architecture (`x64`, `ARM64`, or `x86`) and ranks compatible packages. Users can choose another available package format when appropriate.

### Windows application detection

- Scans installed applications through 64-bit and `WOW6432Node` Windows Registry keys in `HKLM` and `HKCU`.
- Enumerates modern WinRT/UWP packages through `Windows.Management.Deployment.PackageManager`.
- Tracks portable applications installed by Orion Store in a local database:
  `%LocalAppData%\OrionStore\installed_portable.json`.

### Offline reliability

Catalog loading supports multiple remote mirrors, followed by local fallbacks:

1. Remote catalog sources.
2. Local disk cache at `%LocalAppData%\OrionStore\Cache\cached_catalog.json`.
3. Embedded catalog at `Assets/local_apps.json`.

---

## Security & privacy

Security checks are integrated into the download and installation workflow.

| Protection | Implementation |
|---|---|
| **Authenticode inspection** | Inspects embedded digital signatures on downloaded PE binaries (`.exe` and `.msi`) using `X509Certificate2`. Displays signer details, validity, or an explicit **Unsigned** warning before execution. |
| **SHA-256 verification** | Computes and verifies SHA-256 hashes against available catalog and release metadata. |
| **ZIP extraction safety** | Normalizes archive paths and enforces directory-boundary confinement to mitigate Zip Slip path traversal. |
| **Credential protection** | Stores VirusTotal API keys and optional GitHub Personal Access Tokens using Windows DPAPI and `PasswordVault`, not as plain-text application settings. |
| **Platform enforcement** | Validates Windows compatibility in both the UI and download/installation services. |
| **Privacy** | No analytics, advertising SDKs, or tracking cookies. |

> Signature and checksum checks provide useful integrity signals, but they do not guarantee that every downloaded application is safe. Review the publisher and source before installing software.

---

## Project architecture

The repository contains the Windows desktop client alongside the original Android client and legacy web client.

```text
Orion-Store-main/
├── Orion PC/                         # Native Windows desktop application
│   ├── Orion.slnx                    # Visual Studio / .NET solution
│   ├── ARCHITECTURE.md               # Windows architecture and porting specifications
│   ├── README.md                     # Windows client-specific instructions
│   ├── src/
│   │   ├── Orion.Core/               # Platform-agnostic C# domain logic (.NET 8)
│   │   │   ├── Models/               # AppItem, TargetPlatform, InstallTier, StoreConfig
│   │   │   └── Services/             # PlatformParser, AssetResolver, VersionService, HashVerifier
│   │   ├── Orion.Platform.Windows/   # Windows SDK / WinRT integrations (.NET 8 Windows)
│   │   │   └── Services/             # WindowsAppTracker, WindowsInstallerService, DownloadManager
│   │   └── Orion.App/                # WinUI 3 application
│   │       ├── Views/                # HomePage, SearchPage, AppDetailPage, MyAppsPage, etc.
│   │       └── ViewModels/           # MVVM ViewModels with CommunityToolkit.Mvvm
│   └── tests/
│       └── Orion.Tests/              # xUnit test suite (85 automated tests)
├── app/                              # Original Android client (Kotlin, Jetpack Compose)
└── Orion Legacy/                     # Original web client (React + Capacitor)
```

### Component overview

```mermaid
flowchart TD
    UI[Orion.App · WinUI 3] --> CORE[Orion.Core · Domain logic]
    UI --> WIN[Orion.Platform.Windows · Windows integrations]
    CORE --> PARSE[Platform parsing and asset resolution]
    CORE --> HASH[Version and hash verification]
    WIN --> DOWNLOAD[DownloadManager]
    WIN --> INSTALL[WindowsInstallerService]
    WIN --> TRACK[WindowsAppTracker]
    DOWNLOAD --> VERIFY[Signature and checksum checks]
    INSTALL --> VERIFY
    TEST[Orion.Tests · xUnit] -. validates .-> CORE
    TEST -. validates .-> WIN
```

---

## Prerequisites

| Requirement | Supported configuration |
|---|---|
| **Operating system** | Windows 10 version 1809 (build 17763) or later, or Windows 11 |
| **Architecture** | x64 / ARM64 |
| **.NET SDK** | .NET SDK 8.0 or .NET SDK 10.0, as required by the project targets |
| **IDE (optional)** | Visual Studio 2022 v17.8 or later |
| **Visual Studio workloads/templates** | .NET Desktop Development and Windows App SDK C# Templates |
| **Windows App SDK** | Windows App SDK 1.6 Runtime |

Downloads:

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- [Visual Studio 2022](https://visualstudio.microsoft.com/)
- [Windows App SDK downloads](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads)

You can build using Visual Studio or the .NET CLI.

---

## Build, test & run

Run these commands from the repository root. Keep the quoted paths because the project directory contains a space.

### 1. Build the solution

```powershell
dotnet build "Orion PC/Orion.slnx"
```

### 2. Run automated tests

The xUnit test suite covers catalog filtering, platform parsing, install-tier classification, architecture ranking, hash checking, and security enforcement.

```powershell
dotnet test "Orion PC/tests/Orion.Tests/Orion.Tests.csproj"
```

**Reported project status:** 85 tests passing. Run the command above to verify the current checkout.

### 3. Run the application (unpackaged)

```powershell
dotnet run --project "Orion PC/src/Orion.App/Orion.App.csproj"
```

---

## Publishing & packaging

### Standalone self-contained build

Publish a self-contained x64 Windows build without MSIX packaging:

```powershell
dotnet publish "Orion PC/src/Orion.App/Orion.App.csproj" `
  -c Release `
  -r win-x64 `
  --self-contained `
  -p:WindowsPackageType=None
```

Expected output location (confirm against the project's current target framework and build settings):

```text
Orion PC/src/Orion.App/bin/Release/net10.0-windows10.0.26100.0/win-x64/publish/Orion.App.exe
```

### MSIX package

In `Orion.App.csproj`, set the package type to MSIX:

```xml
<WindowsPackageType>MSIX</WindowsPackageType>
```

Then publish:

```powershell
dotnet publish "Orion PC/src/Orion.App/Orion.App.csproj" `
  -c Release `
  -r win-x64 `
  /p:GenerateAppInstallerFile=false `
  /p:AppxPackageSigningEnabled=false
```

> The command above disables package signing. A production MSIX distribution generally needs a signing certificate trusted by the target devices.

---

## Porting decisions from Android

| Android feature | Windows implementation | Decision |
|---|---|---|
| Android `PackageManager` | `WindowsAppTracker` using Registry, WinRT, and the portable-app database | **Replaced** with Windows software detection. |
| Shizuku / Root / ADB | `WindowsInstallerService` for `.exe`, `.msi`, `.msix`, and safe `.zip` workflows | **Replaced** with standard Windows installation handlers and UAC where required. |
| Foreground Download Service | `DownloadManager` with HTTP Range resume and a JSON queue | **Replaced** with a desktop download manager. |
| Android Debloater (Guardian) | None | **Dropped** because it does not apply to the Windows OS architecture and could involve risky registry changes. |
| Unity Ads SDK (Fuel the Code) | None | **Dropped** to maintain a desktop experience without ads or telemetry. |
| Material 3 Expressive UI | WinUI 3 Fluent Design | **Rebuilt** for Windows using Mica, a custom title bar, and `NavigationView`. |

---

## Privacy & Security Model

- **Zero Telemetry & No Ads:** Orion Store PC contains no advertising SDKs, analytics, or telemetry. Monthly Wrapped statistics stay 100% local in `%LocalAppData%\OrionStore\wrapped_stats.json`.
- **IP & Third-Party Visibility:** Standard HTTPS requests to GitHub, jsDelivr, and third-party icon/screenshot hosts expose your IP address to those hosts. Optional VirusTotal lookups (`www.virustotal.com`) reveal the queried file's SHA-256 hash. Optional Orion AI prompts (plus any attached app name/version) are sent to your chosen AI provider.
- **Credential Manager:** GitHub PATs, VirusTotal API keys, and optional Orion AI provider keys are stored in Windows Credential Manager—never in plaintext config files or logs (secrets and URL query strings are redacted in `%LocalAppData%\OrionStore\Logs`).
- **Signed Catalog & Search Index:** Admin catalog overlays, the daily PC search index (`search_index.json.gz`), and self-update checksums (`checksums.sha256`) are verified with an embedded ECDSA P-256 public key and anti-rollback revision checks.

### Outbound Network Calls

| Host | Purpose | When It Happens | Can User Turn It Off? |
|---|---|---|---|
| `raw.githubusercontent.com`, `cdn.jsdelivr.net` | Fetch `Orion-Data` catalog, signed overlay, and daily PC search index | Startup, manual refresh, or scheduled `--background-check` | Offline mode uses local cache/embedded snapshot; background checks can be disabled in Settings |
| `api.github.com`, `codeberg.org`, `gitlab.com` | Fetch release metadata/assets, Orbit checks, Submit validation, Admin commits, Store self-update | Opening app details, checking updates/Orbit, Submit, Admin, or Check for Store Update | Yes (on-demand; background check & Orbit intervals configurable or off) |
| `github.com` (avatars & OAuth device flow) | Publisher avatars and Admin sign-in | Rendering missing app icons or signing in on Admin page | Admin sign-in is manual; cached icons stay local |
| Third-party icon & screenshot URLs | Display app icons and screenshots from catalog entries | Viewing catalog cards or App Detail Overview | Cached locally after first fetch |
| `cloudflare-dns.com`, `dns.google` | DNS-over-HTTPS (DoH) resolution | Only when DoH is enabled in Settings or after a DNS failure | Yes (off by default in Settings → Downloads) |
| `www.virustotal.com` | SHA-256 hash lookup (no file uploads) | Only when user saves a VT key and clicks Check / installs | Yes (off without user key; on-demand on App Detail) |
| WinGet COM / Microsoft WinGet sources | Search, install, upgrade, and list WinGet packages | Searching in Browse or checking/installing WinGet updates | Yes (can be disabled in first-run / WinGet optional) |
| Chosen AI provider (`generativelanguage.googleapis.com`, `api.openai.com`, `api.anthropic.com`, `openrouter.ai`, `api.groq.com`, `api.deepseek.com`, `api.mistral.ai`, or custom) | Fetch model list or stream plain-text AI chat | Only after user enables Orion AI, consents per provider, and clicks Load models / Send | Yes (off by default) |

---

## Hardware Verification Status

- **Automated tests:** All `130` xUnit tests pass (`-p:TreatWarningsAsErrors=true`) and `x64` / `ARM64` builds succeed with 0 warnings.
- **Real-hardware Windows 11 QA:** Clean-machine `x64` and `ARM64` verification (EXE/MSI/ZIP install, first-run dialog, live WinUI 3 UI/High Contrast/200% scaling, WinGet COM, DoH, `--background-check` toast, and Store self-upgrade) is **not yet verified on real hardware**. Results will be recorded in [docs/QA.md](docs/QA.md).

---

## Known Limitations

- **SmartScreen warnings:** Unsigned installers from independent developers trigger Windows Defender SmartScreen warnings; Orion Store warns without blocking.
- **Orbit repositories:** Followed Orbit repositories are added directly by the user and are **not** reviewed by Orion Store.
- **No safety guarantee:** Authenticode signatures and VirusTotal scan results are evidence only, never a guarantee of safety.
- **Uninstall Undo scope:** Only apps present in the Orion catalog can be reinstalled via the Installed page's Undo action; standalone Registry/MSIX apps cannot be automatically reinstalled.

---

## License & credits

### License

Orion Store for PC is a modified Windows version of Orion Store (2026, SubhamPro11), licensed under the **GNU General Public License v3.0 (GPL-3.0)**, preserving the license and copyright notices of the original upstream project. See [LICENSE](LICENSE) for the complete terms.

### Projects and contributors

- **Original Android project:** [RookieEnough/Orion-Store](https://github.com/RookieEnough/Orion-Store) by **RookieZ** ([RookieEnough](https://github.com/RookieEnough)).
- **Catalog repository:** [RookieEnough/Orion-Data](https://github.com/RookieEnough/Orion-Data), maintained transparently by the community.
- **Android components and inspiration:** Install with Options (Zachary Wander), Dhizuku (iamr0s), Shizuku (RikkaApps), and Universal Android Debloater Next Generation.
- **Windows technologies:** Microsoft .NET, Windows App SDK, WinUI 3, CommunityToolkit.Mvvm, and xUnit. See [THIRD_PARTY_LICENSES.md](src/OrionStore/Assets/THIRD_PARTY_LICENSES.md) for full NuGet dependency licenses.

---

<div align="center">
  <strong>Orion Store for PC</strong><br />
  <sub>A native Windows experience for discovering software across platforms.</sub>
</div>
