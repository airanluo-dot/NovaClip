#ifndef PublishDir
#define PublishDir "publish\\win-x64"
#endif
#ifndef OutputDir
#define OutputDir "artifacts\\windows"
#endif
#ifndef ProductVersion
#define ProductVersion "0.0.0.0"
#endif
#ifndef DisplayVersion
#define DisplayVersion ProductVersion
#endif
#ifndef OutputBaseFilename
#define OutputBaseFilename "NovaClip-win-x64-setup"
#endif

#define ProductName "NovaClip"
#define ProductPublisher "Aren Vox"
#define ProductExe "NovaClip.exe"

[Setup]
AppId={{BCF1B1C6-7D05-4E41-8A51-1B401ECF07E1}
AppName={#ProductName}
AppVersion={#DisplayVersion}
AppVerName={#ProductName} {#DisplayVersion}
AppPublisher={#ProductPublisher}
DefaultDirName={localappdata}\\NovaClip\\App
UsePreviousAppDir=no
DefaultGroupName={#ProductName}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=yes
DisableWelcomePage=no
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\\assets\\icons\\NovaClip.ico
UninstallDisplayIcon={app}\\{#ProductExe}
VersionInfoVersion={#ProductVersion}
VersionInfoProductVersion={#ProductVersion}
VersionInfoProductTextVersion={#DisplayVersion}
VersionInfoDescription=NovaClip Bilibili native Windows download manager

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "{#PublishDir}\\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "portable.marker,novaclip-package-manifest.json"

[Icons]
Name: "{autoprograms}\\NovaClip"; Filename: "{app}\\{#ProductExe}"
Name: "{autodesktop}\\NovaClip"; Filename: "{app}\\{#ProductExe}"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Run]
Filename: "{app}\\{#ProductExe}"; Description: "Launch NovaClip"; Flags: nowait postinstall skipifsilent
