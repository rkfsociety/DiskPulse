; DiskPulse Inno Setup 6 installer script

#ifndef MyAppVersion
  #define MyAppVersion "0.1.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\publish\win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\publish\installer"
#endif
#ifndef OutputBaseFilename
  #define OutputBaseFilename "DiskPulse-Setup"
#endif

#define MyAppName "DiskPulse"
#define MyAppPublisher "rkfsociety"
#define MyAppURL "https://github.com/rkfsociety/DiskPulse"
#define MyAppExeName "DiskPulse.exe"
#define MyHelperExeName "DiskPulse.Helper.exe"

[Setup]
AppId={{B8E4C7D2-9A3F-4F5B-8C12-6E4A1D9F0B37}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
SetupIconFile=..\assets\cleaner-icon.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
VersionInfoVersion={#MyAppVersion}.0
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
CloseApplicationsFilter={#MyAppExeName},{#MyHelperExeName}
RestartApplications=no
UsePreviousAppDir=yes

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\{#MyHelperExeName}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent shellexec
Filename: "{app}\{#MyAppExeName}"; Flags: nowait postinstall shellexec; Check: ShouldRelaunchAfterSilentInstall

[UninstallDelete]
Type: filesandordirs; Name: "{localappdata}\Cleaner\updates"
Type: filesandordirs; Name: "{localappdata}\Cleaner\installer"

[Code]
function ShouldRelaunchAfterSilentInstall: Boolean;
begin
  Result := ExpandConstant('{param:relaunch|0}') = '1';
end;

function PrepareToInstall(var NeedsRestart: Boolean): string;
var
  RegisteredDir: string;
  SameInstallation: Boolean;
begin
  Result := '';
  if not FileExists(ExpandConstant('{app}\DiskPulse.exe')) then
    Exit;
  SameInstallation := RegQueryStringValue(HKCU,
    'Software\Microsoft\Windows\CurrentVersion\Uninstall\{B8E4C7D2-9A3F-4F5B-8C12-6E4A1D9F0B37}_is1',
    'Inno Setup: App Path', RegisteredDir);
  if SameInstallation then
    SameInstallation := CompareText(RemoveBackslashUnlessRoot(RegisteredDir),
      RemoveBackslashUnlessRoot(ExpandConstant('{app}'))) = 0;
  if SameInstallation or (ExpandConstant('{param:allowportable|0}') = '1') then
    Exit;
  if WizardSilent then
    Result := 'Для перехода с Portable требуется явное согласие.'
  else if MsgBox('В каталоге найдена автономная копия. Установить приложение в этот каталог?',
    mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES then
    Result := 'Установка отменена.';
end;
