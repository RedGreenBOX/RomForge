#ifndef AppSource
  #error AppSource must point to a published GUI directory
#endif
#ifndef TargetArch
  #error TargetArch must be x64 or arm64
#endif
#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#ifndef CompactOrder
  #define CompactOrder "baseline"
#endif
#if CompactOrder != "baseline" && CompactOrder != "sorted"
  #error Unsupported compression order
#endif
#if TargetArch == "x64"
  #define AllowedArch "x64os"
#elif TargetArch == "arm64"
  #define AllowedArch "arm64"
#else
  #error Unsupported architecture
#endif

[Setup]
AppId=RedGreenBOX.RomForge
AppName=RomForge
AppVersion={#AppVersion}
AppPublisher=RedGreenBOX
AppPublisherURL=https://github.com/RedGreenBOX/RomForge
DefaultDirName={localappdata}\Programs\RomForge
DefaultGroupName=RomForge
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed={#AllowedArch}
ArchitecturesInstallIn64BitMode={#AllowedArch}
MinVersion=10.0.17763
OutputBaseFilename=RomForge-Setup-{#TargetArch}
UninstallDisplayIcon={app}\RomForge.exe
Compression=lzma2/ultra
LZMANumBlockThreads=1
LZMAUseSeparateProcess=yes
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
SetupLogging=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
#if CompactOrder == "sorted"
Source: "{#AppSource}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs sortfilesbyextension sortfilesbyname
#else
Source: "{#AppSource}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
#endif

[Icons]
Name: "{userprograms}\RomForge"; Filename: "{app}\RomForge.exe"; WorkingDir: "{app}"
Name: "{userdesktop}\RomForge"; Filename: "{app}\RomForge.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\RomForge.exe"; WorkingDir: "{app}"; Description: "{cm:LaunchProgram,RomForge}"; Flags: nowait postinstall skipifsilent
