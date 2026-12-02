# Packaging

The Store build is an MSIX package (`src/Recto/Package.appxmanifest`) that registers Recto for `.pdf` files. It bundles .NET; the Store installs the Windows App SDK framework. When packaged, state and extracted attachments live in the package's own folders, since MSIX hides `%LOCALAPPDATA%` writes from other apps.

```powershell
dotnet publish src/Recto/Recto.csproj -c Release -p:Platform=x64 -r win-x64 -p:WindowsPackageType=MSIX
dotnet publish src/Recto/Recto.csproj -c Release -p:Platform=ARM64 -r win-arm64 -p:WindowsPackageType=MSIX
```

Like any publish, building the package needs Visual Studio's C++ build tools ("Desktop development with C++", plus the ARM64 tools for the ARM64 package), as Recto and the File Explorer thumbnail handler it includes, `src/Recto.Thumbnails`, are compiled with Native AOT. The handler is a COM server. The manifest registers it for `.pdf` in a COM surrogate (`dllhost.exe`), and it renders page 1 with the package's `pdfium.dll`. Windows uses it only while packaged Recto is the default PDF app, since packaged handlers attach to the app's own file type, not to `.pdf` itself.

Packages land in `out\AppPackages\`. CI's `msix` job combines them into `Recto_<version>.msixbundle` for Partner Center. They're unsigned; the Store signs them.

To test locally, enable Developer Mode, unpack the package and register the unpacked copy. Don't register the `AppxManifest.xml` under `bin\msix`: that folder has the JIT build, without the Native AOT `Recto.exe` the manifest starts, so the app is listed but won't launch.

```powershell
Expand-Archive out\AppPackages\Recto_1.0.0.0_x64_Test\Recto_1.0.0.0_x64.msix out\msix-layout\x64 -Force
Add-AppxPackage -Register out\msix-layout\x64\AppxManifest.xml
```

Remove with `Get-AppxPackage TonyZhang.RectoPDF | Remove-AppxPackage`. To see thumbnails, make Recto the default PDF app in Settings > Apps > Default apps; Explorer may keep showing icons it already cached until you clear thumbnails in Disk Cleanup.

The manifest's `Name`, `Publisher` and `PublisherDisplayName` are the ones on the app's Product identity page in Partner Center, and `Properties/DisplayName` ("Recto PDF") must be a name reserved there; keep them in step if that ever changes. The Start menu and taskbar show the shorter `VisualElements` `DisplayName`. The version is the manifest's `Identity Version` (last part must be 0), not the project's `<Version>`.

## Windows installer

`tools/installer/Recto.iss` builds per-architecture Inno Setup 7 installers (`Recto-<version>-win-x64-setup.exe` and `Recto-<version>-win-arm64-setup.exe`) containing the unpackaged Native AOT build and `Recto.Thumbnails.dll`. They install per user by default (no UAC prompt) with an option for all-users installation, register Recto under **Open with** and **Settings > Apps > Default apps** without replacing the user's current default PDF viewer, and register the File Explorer thumbnail handler.

```powershell
pwsh tools/installer/build.ps1                # current architecture
pwsh tools/installer/build.ps1 -Arch arm64    # ARM64
```

The script fetches a pinned portable copy of Inno Setup 7 into `out/tools/` (verified by SHA-256) unless `-IsccPath` is supplied, and writes the installer to `out/release/`.

## Releases

The **Release** workflow (`.github/workflows/release.yml`) runs when a version tag (`1.1.0`, `v1.1.0`, `1.1.0-rc.1`) is pushed, or manually via `workflow_dispatch` (leave `tag` blank for a dry-run build). It checks that `src/Recto/Recto.csproj`, `src/Recto/Package.appxmanifest` and `src/Recto/app.manifest` all match the tag's base version, runs `Recto.Tests`, builds the x64 and ARM64 installers, portable zips and Store `.msixbundle`, and publishes the installers, portable zips and `SHA256SUMS.txt` to the GitHub Release. The unsigned `.msixbundle` is kept as a workflow artifact for Partner Center rather than attached to the GitHub Release, since Windows requires MSIX packages to be signed before users can install them directly.
