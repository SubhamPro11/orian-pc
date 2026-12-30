#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef AppArch
  #define AppArch "x64"
#endif
#ifndef PublishDir
  #define PublishDir "..\publish\x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

[Setup]
AppId={{A9E4C3D2-7B1F-4A8D-9E2C-5F6B8D1A3C4E}
AppName=Orion Store
AppVersion={#AppVersion}
AppPublisher=Orion Store Contributors
AppPublisherURL=https://github.com/RookieEnough/Orion-Store
DefaultDirName={autopf}\Orion Store
DefaultGroupName=Orion Store
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE
OutputDir={#OutputDir}
OutputBaseFilename=OrionStore-{#AppVersion}-win-{#AppArch}-setup
SetupIconFile=..\src\OrionStore\Assets\AppIcon.ico
UninstallDisplayIcon={app}\OrionStore.exe
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible arm64
ArchitecturesInstallIn64BitMode=x64compatible arm64
PrivilegesRequired=lowest

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Orion Store"; Filename: "{app}\OrionStore.exe"; IconFilename: "{app}\Assets\AppIcon.ico"
Name: "{autodesktop}\Orion Store"; Filename: "{app}\OrionStore.exe"; IconFilename: "{app}\Assets\AppIcon.ico"; Tasks: desktopicon

[Run]
Filename: "{app}\OrionStore.exe"; Description: "{cm:LaunchProgram,Orion Store}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "schtasks.exe"; Parameters: "/Delete /TN ""OrionStoreBackgroundUpdateCheck"" /F"; Flags: runhidden; RunOnceId: "RemoveOrionBgTask"
