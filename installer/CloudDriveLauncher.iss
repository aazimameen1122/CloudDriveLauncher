; Cloud Drive Launcher installer (Inno Setup)
; Built by the GitHub Actions release workflow from the publish folder.

#define AppName "Cloud Drive Launcher"
#define AppVersion "3.0.0"
#define AppPublisher "Aazim Ameen"
#define AppExe "CloudDriveLauncher.exe"

[Setup]
AppId={{0AF97104-55A9-451B-95E6-01F2D9CB4748}}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL=https://github.com/aazimameen1122/CloudDriveLauncher
DefaultDirName={autopf}\CloudDriveLauncher
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputDir=..\release-out
OutputBaseFilename=CloudDriveLauncher-{#AppVersion}-Setup
SetupIconFile=..\src\CloudDriveLauncher\app.ico
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
UninstallDisplayIcon={app}\{#AppExe}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"
Name: "startup"; Description: "Open Cloud Drive Launcher when Windows starts"; GroupDescription: "Startup:"

[Files]
Source: "..\publish\CloudDriveLauncher.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\publish\tools\rclone.exe"; DestDir: "{app}\tools"; Flags: ignoreversion
Source: "..\publish\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\publish\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\publish\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; \
  ValueType: string; ValueName: "CloudDriveLauncher"; \
  ValueData: """{app}\{#AppExe}"""; Tasks: startup; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#AppExe}"; Description: "Launch {#AppName}"; \
  Flags: nowait postinstall skipifsilent
