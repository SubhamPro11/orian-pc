# Orion Store PC — Manual QA Checklist (Sections 2–10)

All items below are marked `NOT VERIFIED` until executed manually on a clean Windows 11 machine (**x64** and **ARM64**).

## Clean-Machine Install, Upgrade & Uninstall (x64 & ARM64)
1. **Fresh Install (EXE, MSI, Portable ZIP):**
   - Run `OrionStore-<ver>-win-<arch>-setup.exe`, `OrionStore-<ver>-win-<arch>.msi`, and extract `OrionStore-<ver>-win-<arch>-portable.zip` on a clean Windows 11 machine -> Verify Start menu shortcut, app icon, `resources.pri` / `OrionStore.pri`, `Assets\local_apps.json.gz`, `Assets\LICENSE.txt`, and `Assets\THIRD_PARTY_LICENSES.md` are present and app launches cleanly. (`NOT VERIFIED`)
2. **Store Self-Upgrade:**
   - Install an older signed version, trigger **Check for Store Update** in Settings -> Advanced -> Verify `SelfUpdateService` verifies `checksums.sha256` + `checksums.sha256.sig` and prompts before running the newer installer. (`NOT VERIFIED`)
3. **Clean Uninstall:**
   - Uninstall via Windows Settings -> Apps (for EXE and MSI) -> Verify app files, shortcuts, and the `OrionStoreBackgroundUpdateCheck` scheduled task are removed cleanly. (`NOT VERIFIED`)

---

## Section 2: Download Engine (Multi-part, Resume, DoH)
1. **Multi-part range download:** Start a download from a server supporting `Accept-Ranges: bytes` -> Verify `.part.0..3` files are created and merged cleanly, and SHA-256 passes. (`NOT VERIFIED`)
2. **Pause / Restart / Resume:** Pause an active download, close `OrionStore.exe`, reopen, and click **Resume** -> Verify progress resumes from `.parts.json` without restarting from 0%. (`NOT VERIFIED`)
3. **200 OK fallback:** Download from a URL returning `200 OK` instead of `206` -> Verify it discards parts and completes via single-stream. (`NOT VERIFIED`)
4. **Tampered `.parts.json`:** Edit `.parts.json` with out-of-bounds offset and resume -> Verify it rejects the file and restarts cleanly. (`NOT VERIFIED`)
5. **Disk space check & speed limit:** Set speed limit (e.g. `512 KB/s`) in Settings -> Downloads and verify throughput is capped across parts. (`NOT VERIFIED`)
6. **DNS-over-HTTPS:** Enable DoH in Settings -> Downloads and click **Test Connection** -> Verify plain-language summary and TLS validation. (`NOT VERIFIED`)

## Section 3: Install Safety & Local Install
1. **Signed vs Unsigned EXE/MSI/MSIX:** Install a signed Microsoft/vendor installer and an unsigned OSS installer -> Verify Authenticode status ("Signed and valid" vs "Unsigned" warning without blocking). (`NOT VERIFIED`)
2. **Confirm-before-run & safety note:** Verify every install prompt displays size, SHA-256, publisher, and `"A valid signature or clean VirusTotal scan is evidence, not a guarantee of safety."` (`NOT VERIFIED`)
3. **VirusTotal hash lookup:** Add a free VirusTotal key in Settings -> Security -> Inspect an app or local file -> Verify SHA-256-only lookup, vendor count, and report link. (`NOT VERIFIED`)
4. **Drag-and-drop & single instance:** Drag a `.msi` onto the window, and run `OrionStore.exe "C:\path\to\app.exe"` while another instance is open -> Verify it forwards to the running window. (`NOT VERIFIED`)

## Section 4: Background Updates & Ignored Updates
1. **Scheduled task lifecycle:** Toggle **Enable scheduled update notifications** ON in Settings -> Updates -> Verify `OrionStoreBackgroundUpdateCheck` exists in Task Scheduler (`schtasks /Query /TN OrionStoreBackgroundUpdateCheck`). Toggle OFF -> Verify task is removed. (`NOT VERIFIED`)
2. **Headless `--background-check`:** Run `OrionStore.exe --background-check` -> Verify no window flashes, `Last checked` updates in Settings, and a Windows toast appears when new updates exist. (`NOT VERIFIED`)
3. **Toast click:** Close Orion Store, click the update toast -> Verify Orion Store opens directly to **Updates**. (`NOT VERIFIED`)
4. **Ignored updates:** Ignore an update on **Updates** -> Verify it disappears and appears under **Ignored Updates** in Settings with working **Undo**. (`NOT VERIFIED`)

## Section 5: Catalog Depth & Signed Search Index
1. **Offline first launch:** Disconnect network, clear `%LocalAppData%\OrionStore\Cache`, launch Orion Store -> Verify embedded PC snapshot (`local_apps.json.gz`) loads and Android/TV tabs in Browse show the offline PC-only snapshot notice. (`NOT VERIFIED`)
2. **Catalog freshness:** Reconnect, refresh catalog in Settings -> Advanced -> Verify freshness updates to `"Updated just now"`. Disconnect and reopen -> Verify freshness reflects the cache file's own timestamp. (`NOT VERIFIED`)
3. **Signed search index:** Search for an app not in the initial view (including non-ASCII/Devanagari queries) -> Verify local search works without 404 requests. (`NOT VERIFIED`)

## Section 6: Orbit (Follow Any Repo)
1. **Follow & asset selection:** Paste a GitHub, GitLab (including subgroup), and Codeberg URL in **Orbit** -> Verify transparent architecture/installer rule explanation, `"Orbit apps are not reviewed by Orion Store."` notice, and `"No checksum published"` when no digest exists. (`NOT VERIFIED`)
2. **Pattern memory:** Select an alternate asset (e.g. portable ZIP) -> Check a newer release -> Verify pattern without version selects the matching asset automatically. (`NOT VERIFIED`)
3. **Unknown version & confirmation:** Verify outside-store apps display `unknown` and produce no false update until user confirms version. (`NOT VERIFIED`)
4. **Export / Import:** Export Orbit list to JSON and re-import -> Verify invalid URLs/traversal filenames are skipped. (`NOT VERIFIED`)

## Section 7: Orion AI (Optional)
1. **Off by default & consent:** Open **Orion AI** -> Verify consent screen blocks chat until accepted, states local history storage and user-pays terms, and re-prompts when switching providers. (`NOT VERIFIED`)
2. **Load models & streaming:** Enter API key -> Click **Load models** -> Send a prompt with optional app context preview -> Verify streaming response, **Stop**, **Copy**, and **Delete all history**. (`NOT VERIFIED`)

## Section 8: UI/UX, Accessibility & Settings (Windows App SDK 1.8.260921001)
1. **Command Palette & shortcuts:** Press `Ctrl+K` -> Verify Command Palette opens with Narrator announcement, arrow keys + Enter, `Tab` focus trap, focus restore on `Esc`, `Ctrl+1..7` matching sidebar order, and `Esc` back navigation. (`NOT VERIFIED`)
2. **Pages & states:** Verify Discover (Updates card, skeletons, Hidden Gems), Browse (Category/Source/License/Stream filters, Grid/List, Compact), App Detail (`Pivot` tabs, `FlipView` screenshots, safe changelog, `"Check VirusTotal"`), Downloads (sidebar badge, ETA, `Open folder`, failure `Expander`), and Installed (uninstall confirmation + `Undo (Reinstall)`). (`NOT VERIFIED`)
3. **First run, themes & accessibility:** Test first-run setup on clean profile, window size/position restore, Dark / Light / High Contrast themes, 200% text scaling at `900x600` and `1920x1080`, and `Settings` search + Export/Import. (`NOT VERIFIED`)
4. **Empty / Offline / Error / Rate-limit states:** Disconnect network and verify global Offline banner on every page; trigger GitHub 403/429 and verify global Rate-limit banner; clear catalog/queue/installed lists and verify empty-state cards on Discover, Browse, Updates, Installed, Downloads, Orbit, and Orion AI. (`NOT VERIFIED`)
5. **High contrast:** Enable Windows High Contrast (Aquatic/Desert/Dusk) -> Verify QR placeholder, InfoBars, borders, and text remain legible without hard-coded colors. (`NOT VERIFIED`)
6. **Published `resources.pri` & `x:Uid`:** Install via `.exe` setup and `.msi` (or extract portable `.zip`), verify `resources.pri` and `Assets\THIRD_PARTY_LICENSES.md` exist in the install folder, and launch from the install folder (not Visual Studio) to verify `x:Uid` titles and **View Third-Party Licenses** load properly. (`NOT VERIFIED`)

## Performance Checklist (Release, Cached Catalog)
1. **Diagnostics flag:** Launch `OrionStore.exe --perf` (or set `ORION_PERF=1`), verify `%LocalAppData%\OrionStore\Logs\perf_*.log` records `FIRST_VISIBLE_FRAME < 1500 ms` with no personal data, and verify normal launches without `--perf` create no `perf_*.log`.
2. **Page navigation:** Switch between **Discover**, **Browse**, **Updates**, **Installed**, **Downloads**, and **Settings** -> verify each `NAV_RENDERED` completes in `< 150 ms` without multi-second UI stalls.
3. **Scrolling & search:** Scroll **Browse** with the full catalog (Grid and List views) -> verify smooth 60 fps scrolling with no hitching; type rapidly in the title-bar search box and `Ctrl+K` palette -> verify responsive typing (`< 100 ms`).
4. **Idle & memory:** Leave the app idle for 60 s and after 10 minutes of use -> verify idle CPU stays near `0%` and Working Set stays `< 300 MB`. (`10-min sustained memory: NOT VERIFIED`)

---

## QA Results (Fill In After Real-Hardware Testing)

| Machine (x64 / ARM64) | Windows 11 Build | Commit / Tag | Result | Notes |
|---|---|---|---|---|
| | | | | |
