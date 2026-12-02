; Inno Setup 7 script for Recto (x64 and ARM64).
; Built via tools/installer/build.ps1 (or directly with ISCC.exe passing /DAppVersion, /DAppFileVersion, /DAppArch, /DSourceDir, /DOutputDir).

#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif
#ifndef AppFileVersion
  #define AppFileVersion "1.1.0.0"
#endif
#ifndef AppArch
  #define AppArch "x64"
#endif
#ifndef SourceDir
  #define SourceDir "..\..\out\installer-stage\win-" + AppArch
#endif
#ifndef OutputDir
  #define OutputDir "..\..\out\release"
#endif
#ifndef OutputBaseFilename
  #define OutputBaseFilename "Recto-" + AppVersion + "-win-" + AppArch + "-setup"
#endif

#if AppArch == "arm64"
  #define ArchFilter "arm64"
#elif AppArch == "x64"
  #define ArchFilter "x64compatible"
#else
  #error Unsupported AppArch (expected x64 or arm64)
#endif

#define AppName "Recto"
#define AppExeName "Recto.exe"
#define AppPublisher "Tony Zhang"
#define AppURL "https://github.com/ZTL-UwU/Recto"

[Setup]
; Stable GUID shared across x64 and ARM64 so upgrades replace in place.
AppId={{A63302C3-9FC3-40A0-9732-83A73C159FCD}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}/issues
AppUpdatesURL={#AppURL}/releases
VersionInfoVersion={#AppFileVersion}
VersionInfoProductName={#AppName}
VersionInfoProductVersion={#AppVersion}
VersionInfoCompany={#AppPublisher}
VersionInfoCopyright=Copyright (c) 2026 {#AppPublisher}
VersionInfoDescription={#AppName} Setup

; Matches TargetPlatformMinVersion in src/Recto/Recto.csproj (Windows 11 22H2+).
MinVersion=10.0.22621
SetupArchitecture=x64
ArchitecturesAllowed={#ArchFilter}
ArchitecturesInstallIn64BitMode={#ArchFilter}

; Per-user install by default (no UAC prompt); users can still choose all-users or pass /ALLUSERS.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
AllowNoIcons=yes

LicenseFile=..\..\LICENSE
SetupIconFile=..\..\src\Recto\Assets\AppIcon.ico
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExeName}

WizardStyle=modern dynamic
ShowLanguageDialog=auto
Compression=lzma2/ultra64
SolidCompression=yes

ChangesAssociations=yes
CloseApplications=yes
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=no

OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}

[Languages]
; Matches the languages Recto ships in src/Recto/Strings.
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "french"; MessagesFile: "compiler:Languages\French.isl"
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs restartreplace uninsrestartdelete

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Registry]
; ProgID for .pdf files (does not override the user's current default PDF app).
Root: HKA; Subkey: "Software\Classes\Recto.PDF"; ValueType: string; ValueName: ""; ValueData: "PDF Document"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\Recto.PDF"; ValueType: string; ValueName: "FriendlyTypeName"; ValueData: "PDF Document"
Root: HKA; Subkey: "Software\Classes\Recto.PDF"; ValueType: string; ValueName: "TypeOverlay"; ValueData: "{app}\{#AppExeName},0"
Root: HKA; Subkey: "Software\Classes\Recto.PDF\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExeName}"",0"
Root: HKA; Subkey: "Software\Classes\Recto.PDF\Application"; ValueType: string; ValueName: "ApplicationName"; ValueData: "{#AppName}"
Root: HKA; Subkey: "Software\Classes\Recto.PDF\Application"; ValueType: string; ValueName: "ApplicationIcon"; ValueData: """{app}\{#AppExeName}"",0"
Root: HKA; Subkey: "Software\Classes\Recto.PDF\shell\open"; ValueType: string; ValueName: "FriendlyAppName"; ValueData: "{#AppName}"
Root: HKA; Subkey: "Software\Classes\Recto.PDF\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExeName}"" ""%1"""
Root: HKA; Subkey: "Software\Classes\Recto.PDF\ShellEx\{{e357fccd-a995-4576-b01f-234630154e96}"; ValueType: string; ValueName: ""; ValueData: "{{54e57302-4f85-47eb-8be3-76ee7e671857}"

; Offer Recto in File Explorer's "Open with" menu for .pdf.
Root: HKA; Subkey: "Software\Classes\.pdf\OpenWithProgids"; ValueType: none; ValueName: "Recto.PDF"; Flags: uninsdeletevalue

; Register for Settings > Apps > Default apps.
Root: HKA; Subkey: "Software\Recto"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Recto\Capabilities"; ValueType: string; ValueName: "ApplicationName"; ValueData: "{#AppName}"
Root: HKA; Subkey: "Software\Recto\Capabilities"; ValueType: string; ValueName: "ApplicationDescription"; ValueData: "A simple PDF viewer for Windows 11"
Root: HKA; Subkey: "Software\Recto\Capabilities"; ValueType: string; ValueName: "ApplicationIcon"; ValueData: """{app}\{#AppExeName}"",0"
Root: HKA; Subkey: "Software\Recto\Capabilities\FileAssociations"; ValueType: string; ValueName: ".pdf"; ValueData: "Recto.PDF"
Root: HKA; Subkey: "Software\RegisteredApplications"; ValueType: string; ValueName: "Recto"; ValueData: "Software\Recto\Capabilities"; Flags: uninsdeletevalue

; File Explorer PDF thumbnail handler COM server (must match ThumbnailProvider.Clsid in src/Recto.Thumbnails).
Root: HKA; Subkey: "Software\Classes\CLSID\{{54e57302-4f85-47eb-8be3-76ee7e671857}"; ValueType: string; ValueName: ""; ValueData: "Recto PDF Thumbnails"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\CLSID\{{54e57302-4f85-47eb-8be3-76ee7e671857}\InprocServer32"; ValueType: string; ValueName: ""; ValueData: "{app}\Recto.Thumbnails.dll"
Root: HKA; Subkey: "Software\Classes\CLSID\{{54e57302-4f85-47eb-8be3-76ee7e671857}\InprocServer32"; ValueType: string; ValueName: "ThreadingModel"; ValueData: "Both"

; App Paths so "Recto" works from Run / ShellExecute.
Root: HKA; Subkey: "Software\Microsoft\Windows\CurrentVersion\App Paths\{#AppExeName}"; ValueType: string; ValueName: ""; ValueData: "{app}\{#AppExeName}"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Microsoft\Windows\CurrentVersion\App Paths\{#AppExeName}"; ValueType: string; ValueName: "Path"; ValueData: "{app}"

[Run]
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(AppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
