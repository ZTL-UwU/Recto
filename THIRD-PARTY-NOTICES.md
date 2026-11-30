# Third-party notices

Recto ships with the components below. The build copies this file and the license texts into the `licenses` folder next to `Recto.exe`, so they go out with every build.

## PDFium

- Built from PDFium branch `chromium/8154` (`159.0.8154`) by Recto's own `Build PDFium` workflow (`.github/workflows/pdfium.yml`).
- License: BSD-3-Clause, plus Apache-2.0 for parts of the code. Full text: [`licenses/PDFium/pdfium.txt`](licenses/PDFium/pdfium.txt).

`pdfium.dll` has these libraries from the PDFium tree built in. Their license texts are in [`licenses/PDFium`](licenses/PDFium), collected from the `chromium/8154` PDFium checkout by `tools/pdfium/build.ps1`; that folder lists what the build links.

| Library | License | Text |
| --- | --- | --- |
| Abseil | Apache-2.0 | `abseil.txt` |
| Anti-Grain Geometry 2.3 | AGG license (permissive) | `agg23.txt` |
| Dragonbox | Apache-2.0 with LLVM Exceptions, BSL-1.0 | `dragonbox-Apache2-LLVM.txt`, `dragonbox-Boost.txt` |
| fast_float | MIT | `fast_float.txt` |
| FreeType | FreeType License | `freetype.txt` |
| HarfBuzz | MIT ("Old MIT") | `harfbuzz.txt` |
| Highway | Apache-2.0 | `highway.txt` |
| ICU | Unicode License v3 | `icu.txt` |
| Little CMS | MIT | `lcms.txt` |
| libjpeg-turbo | IJG License, BSD-3-Clause, zlib | `libjpeg_turbo.ijg`, `libjpeg_turbo.md` |
| OpenJPEG | BSD-2-Clause | `libopenjpeg.txt` |
| libpng | PNG Reference Library License v2 | `libpng.txt` |
| LLVM | Apache-2.0 with LLVM Exceptions | `llvm-libc.txt` |
| simdutf | MIT | `simdutf.txt` |
| zlib | zlib License | `zlib.txt` |

When PDFium is updated, copy the `licenses` folder from the new `pdfium-<version>` GitHub Release into `licenses/PDFium`.

## .NET

- The .NET 10 runtime, compiled into `Recto.exe` and the File Explorer thumbnail handler with Native AOT.
- License: MIT, plus the third-party notices of the libraries the runtime includes. The build copies both from the .NET runtime pack it used to `licenses/dotnet-LICENSE.txt` and `licenses/dotnet-THIRD-PARTY-NOTICES.txt`.

## Windows SDK projection (C#/WinRT)

- Package: `Microsoft.Windows.SDK.NET.Ref` 10.0.26100.87, the .NET projection of the Windows APIs with the C#/WinRT runtime (`WinRT.Runtime`), compiled into `Recto.exe`.
- License: the Windows SDK license terms, <https://aka.ms/WinSDKLicenseURL>. C#/WinRT itself is MIT (<https://github.com/microsoft/CsWinRT>).

## Windows App SDK

- Packages: the Windows App SDK 2.7.0 components `Microsoft.WindowsAppSDK.Runtime`, `.WinUI`, `.Foundation`, `.InteractiveExperiences` and `.Base`. The unpackaged build deploys them self-contained (their runtime DLLs ship in the app folder); the Store installs them with the MSIX package as a framework package.
- License: Microsoft Software License Terms for the Windows App SDK, plus Microsoft's third-party notices. The build copies both from the NuGet package to `licenses/WindowsAppSDK-license.txt` and `licenses/WindowsAppSDK-NOTICE.txt`. Before distributing, check the distributable-code section of those terms.
