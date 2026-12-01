# BetterMoldSign

<img src="assets/branding/BetterMoldSign.png" width="96" alt="BetterMoldSign icon" />

A Windows signing app and local signing server built with C#/.NET 11 and WinUI 3. BetterMoldSign connects websites and documents to certificates held by Windows CSP/CNG providers, supported STISC ePass tokens, and configured PKCS#11 middleware. Signing keys stay in their providers. Each signature requires local approval; token PINs are never stored.

## Current features

- Ordered PDF queues with sequential signing, per-document verification results and modal previews, stamp placement, and reusable appearance profiles with ordered text rows, installed PDF-compatible fonts, and millimetre sizing.
- Legacy local endpoints for MSign and MPass, with exact website permissions and separate local approval.
- Grouped Windows and token certificates with immediately saved signing permissions, certificate information, and removal from Windows and saved preferences. Independent signing on the supported ePass token profile, plus optional PKCS#11 providers.
- Light, dark, and Windows themes; English, Romanian and Russian UI; tray status with configurable colors; per-user startup at sign-in.
- Installer updates announced on launch and installed only after approval.
- A diagnostics page with version, build, installation and local service information.
- Local usage history under **Server → Usage history**, with inclusive local-date filters and stable paging.

The WinUI app and signing server run as separate processes in the signed-in user's session. Configuration, certificate permissions, appearance profiles, and artwork share one SQLite database. The WPF controller remains available as a fallback.

The MoldSign-style preset uses a 58.8 × 20.79 mm stamp: 28% of A4 width and 7% of A4 height. Its maximum font size is 10 pt; text shrinks when needed to fit. Profile text rows have an order, optional key, value, and optional border. Imported images are stored in the profile's database record; saving a replacement or removal updates that record. The mouse Back button follows the parent shown in settings breadcrumbs.

This is an actively developed implementation, not full MoldSign Desktop Suite parity. The document UI currently handles PDFs. Provider availability depends on installed middleware and hardware; certificate discovery alone does not prove key access, qualified status, or portal acceptance. PAdES timestamps are supported; automatic long-term validation enrichment is not implemented.

PDF queues accept up to 100 documents, each at most 10 MiB. The file list stays inside the drop area. Add files at any time while idle; drag them to change the signing order. Each signature opens its own local review, where you choose the signing certificate and appearance profile, followed by a save dialog. Changing the certificate clears the entered PIN. Website requests retain the certificate selected by that website. Canceling stops the queue; canceling the save dialog keeps the signed result available to save without signing again. Original files are preserved. Verification reports cryptographic integrity and later document changes, not certificate trust or revocation; displayed signing times are the document's reported values.

Preview opens over the main app with a dimmed background, one top-right close button and floating bottom controls. The app title bar returns when the preview closes. Choose a fading top header or compact side details under **App configuration → Appearance**. Details hide after a few seconds or when interacting with the document; move to the top edge, use the information button or press **I** to show them again. Escape closes the preview. Opening a preview does not verify signatures; use **Verify documents** to run verification. Previewing a changed file clears any stale verification result.

Theme and language changes under **App configuration → Appearance** save immediately in the shared SQLite database and apply to subsequent signing and PIN windows without restarting the server. Translations live in `src/BetterMoldSign.Core/Localization/Strings*.resx`; keep resource keys and format placeholders consistent across English, Romanian and Russian. Certificate identities, file paths and user-defined signature text remain unchanged.

Certificates and appearance profiles are under **App configuration → Signatures**; tray colors are under **App configuration → Appearance → Tray icon**. The signing review includes a bottom toolbar for page navigation, zoom and fit-to-page.

Usage history begins with locally approved operations made by this version of the server when it runs with a profile database. It records UTC time, website origin or local-app scope, certificate fingerprint and display identity, provider, optional appearance profile name and signing outcome. It contains no documents, filenames, challenges, signatures or PINs, and is never exposed through browser endpoints. MPass entries describe a locally created authentication signature; the app cannot determine whether the portal accepted the login. If final history persistence is interrupted, the entry remains **Outcome unconfirmed** and an already-created signature is still returned. Copying the database also transfers this history. Schema 3 adds history without changing existing settings; earlier app versions cannot open an upgraded database.

## Build from source

Use Windows x64, PowerShell 7.4 or newer, and .NET SDK **11.0.100** (pinned in `global.json`).

```powershell
dotnet restore BetterMoldSign.slnx --locked-mode
dotnet build BetterMoldSign.slnx -c Release --no-restore -m:1
dotnet run --project src/BetterMoldSign.WinUI -c Release --no-build --no-launch-profile
```

The server can also run separately with `dotnet run --project src/BetterMoldSign.Server --no-launch-profile`. It must run in an interactive user session, rather than as a session-0 Windows service, so consent and PIN dialogs remain available.

The projects are split into `Core` (cryptography, providers and profiles), `Server` (loopback API and consent), `WinUI` (desktop app), `Updater` (installer handoff), and `Desktop` (WPF fallback). Automated regression checks live in `tests`; build output is excluded from source control.

App artwork lives in `assets/branding`. After editing the SVG, regenerate the PNG and multi-resolution Windows icon with `pwsh -STA -File scripts/Export-BrandAssets.ps1` on Windows. The tray status icon is separate.

For an isolated visual check, build the WinUI project with `-p:PreviewApp=true`. This produces `BetterMoldSign.Preview.exe` with a distinct application identity. Launch it with `--database <absolute-test-db-path> --preview-pdf <absolute-pdf-path> ...` using a test database with server auto-start disabled. The file-preload argument is compiled only into preview builds.

## Build the installer

```powershell
./scripts/Build-Installer.ps1
```

The script builds `artifacts/installer/BetterMoldSign-<version>-win-x64-setup.exe` and `SHA256SUMS.txt`. This smaller setup embeds the app MSI and downloads only missing x64 .NET 11 Desktop and ASP.NET Core runtimes from Microsoft. Prerequisites are SHA-512 pinned in `installer/prerequisites.json`; system-wide runtime installation can require administrator approval. The app, server and updater share these runtimes. WinUI and its required native components remain app-local, so no separate Windows App SDK installation is needed. The SDK's unused AI, machine-learning, search and widget packages are excluded at the package-reference level. WPF and signing code are not trimmed.

For offline deployment and compatibility with older app updaters, run `./scripts/Build-Installer.ps1 -Offline`. It builds `artifacts/installer/offline/BetterMoldSign-<version>-win-x64.msi` with private .NET runtimes. This optional package is larger and has no runtime-download requirement. Both packages use the same application version, per-user MSI upgrade family, configuration database and startup shortcuts. Version comes from `Version.props`.

Run a newer setup or offline MSI over the existing installation; it replaces the older app automatically, with no manual uninstall. Settings and signing certificates are preserved during upgrades and uninstall. Shared Microsoft runtimes are retained on uninstall. Finish signing, stop the BetterMoldSign server, and exit its tray app before a manual upgrade. The current installers are unsigned. The smaller setup needs internet access when a prerequisite is missing; first-install transfer size includes those separate runtime downloads.

The default installation directory is recommended. Versions before 0.1.11 did not restore manually overridden MSI directories during removal; upgrading such a custom installation may leave unused files in that directory. New packages remember their installation directory for maintenance and uninstall. No wildcard cleanup is performed against existing installations.

No proprietary vendor DLL is required to build or sign using the independent provider. PIN maintenance for that provider needs the optional ePass vendor component. Authorized local builds can supply its reviewed, hash-pinned DLL with `-PinMiddlewarePath C:\path\eps2003csp11.dll`. GitHub builds omit both that DLL and its otherwise unused x86 PIN helper. Configured PKCS#11 providers can offer their own supported PIN maintenance.

## GitHub builds and releases

Pull requests and pushes to `main` run the Windows build and upload the small setup under **Actions → Build and release → Artifacts**. The separate artifact ending in `-offline` contains the larger compatibility MSI. Private-repository downloads require GitHub sign-in. The build verifies package contents, runtime declarations, prerequisite hashes and update-package identity, and enforces a maximum 59.48 MB small-setup size.

Dependabot checks NuGet packages and GitHub Actions every Monday at 09:00 Europe/Chisinau. NuGet minor/patch updates are grouped; major upgrades stay separate. Action updates are grouped and keep their commit pins. Pull requests run the existing build and checks and remain open for manual review and merging. Dependabot alerts and security updates are enabled independently of the weekly version-update schedule.

Downloaded artifact ZIPs and installers include the app version. Use `BetterMoldSign-<version>-win-x64-setup.exe` for normal installation; `BetterMoldSign-<version>-win-x64.msi` is the offline/older-updater compatibility package.

For a release, update `Version.props`, run `dotnet restore BetterMoldSign.slnx --force-evaluate` to refresh project-version lock metadata, commit the updated files, then push the matching tag:

```powershell
git tag v0.1.11
git push origin v0.1.11
```

The tag must match the source version. After successful checks, the workflow publishes the setup EXE, compatibility MSI and checksum file to GitHub Releases. Each release must have a higher three-part version. GitHub Action dependencies are pinned to reviewed commits; release publishing has a separate, restricted job.

## App updates

The app checks this repository's latest stable GitHub Release once per launch. It prompts before downloading, verifies GitHub's SHA-256 digest and the installer's product/version identity, and prefers the prerequisite-aware setup EXE. If a release offers only the older MSI format, its MSI identity, architecture and scope are validated. Older installed apps still receive the self-contained compatibility MSI, so their update path does not suddenly require a missing shared runtime. The updater runs from a staging directory so installed files can be replaced. Pending signing or PIN operations block shutdown. The app reopens afterward and restores a previously running server without changing the saved startup preference. Windows is never restarted automatically.

Automatic checks require **public Releases**: no GitHub token is embedded in the application. While the repository is private, startup checks remain quiet; **App configuration → Updates** can open Releases for an authenticated browser download. Development copies also use browser downloads rather than replacing themselves through MSI.

## Configuration and trust

The default profile is `%LOCALAPPDATA%\BetterMoldSign\profile.db`. Close the app and server before copying it between machines. Artwork and preferences transfer; signing keys, token PINs, Windows certificate trust, and usable machine-specific control credentials do not.

Keep this database private: it also contains account-scoped control data. Transferring it does not grant Windows certificate trust or access to another machine's signing keys.

The app prepares its own localhost TLS identity and requests approval before trusting that certificate. Default listeners use ports `18480` and `18443`; another signing server must release those ports before BetterMoldSign can use them. Signing and timestamp chains remain subject to Windows trust and relying-party validation.

## Dependencies

Third-party notices and licenses are in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) and `licenses/`. This repository contains replacement source code, not original application binaries, decompilation output, local keys, or investigation archives.
