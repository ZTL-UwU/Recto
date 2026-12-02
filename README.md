<p align="center">
  <img alt="Recto hero image" src="./.github/assets/hero.png" />
</p>

A simple PDF viewer for Windows 11, modeled on [GNOME Papers](https://apps.gnome.org/Papers/) and built with WinUI 3.

## Install

### Microsoft Store

<a href="https://get.microsoft.com/installer/download/9NBKNQSJHV5L?referrer=appbadge" target="_self">
  <img src="https://get.microsoft.com/images/en-us%20light.svg" width="200" alt="Download from Microsoft Store" />
</a>

### WinGet

```powershell
winget install Recto
```

### Installer

Download the x64 or ARM64 installer (`Recto-*-setup.exe`) or portable `.zip` from [GitHub Releases](https://github.com/ZTL-UwU/Recto/releases/latest).

## Building from source

```powershell
dotnet build src/Recto/Recto.csproj -c Release
```

## Performance

<p align="center">
  <img alt="Time to first page and memory use of Recto, Microsoft Edge, Firefox, Adobe Acrobat and SumatraPDF, and File Explorer thumbnail time of Recto, Adobe Acrobat, SumatraPDF and PowerToys, on a 2-page document, a 1,000-page document and the 197,992-page Undying Dusk" src="./.github/assets/benchmark.png" />
</p>

Measured with the [benchmark tool](docs/tools.md#benchmark). The third document is Undying Dusk, a game made as a 197,992-page PDF; the apps marked skipped were not run on it. It's not a rigorous benchmark: an app can't be asked when its first page is ready, so the tool watches the screen for it and the times are only approximate. Take the numbers with a grain of salt. They reflect the overall experience more than exact speed.

## Credits

- [GNOME Papers](https://apps.gnome.org/Papers/) for inspiration
- [PDFium](https://pdfium.googlesource.com/pdfium/) for PDF rendering

## License

[MIT License](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md) · [Privacy policy](PRIVACY.md)
