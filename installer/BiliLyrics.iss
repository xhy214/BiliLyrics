#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif

[Setup]
AppId={{05383423-5752-414B-949F-433BCC0B766F}
AppName=BiliLyrics
AppVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\BiliLyrics
DefaultGroupName=BiliLyrics
DisableDirPage=no
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
UninstallDisplayIcon={app}\BiliLyrics.exe
CloseApplications=yes
RestartApplications=no
OutputDir=..\setup-output
OutputBaseFilename=BiliLyrics-Setup-win-x64
WizardStyle=modern

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Files]
Source: "..\preview\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\BiliLyrics"; Filename: "{app}\BiliLyrics.exe"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "BiliLyrics"; ValueData: """{app}\BiliLyrics.exe"" --autostart"; Flags: uninsdeletevalue; Check: ShouldRegisterAutostart
Root: HKCU; Subkey: "Software\BiliLyrics"; ValueType: none; Flags: uninsdeletekeyifempty
Root: HKCU; Subkey: "Software\BiliLyrics"; ValueType: dword; ValueName: "Installed"; ValueData: "1"; Flags: uninsdeletevalue

[Run]
Filename: "{app}\BiliLyrics.exe"; Flags: nowait skipifsilent; Description: "启动 BiliLyrics"

[Code]
function ShouldRegisterAutostart: Boolean;
begin
  Result := not RegValueExists(HKCU, 'Software\BiliLyrics', 'Installed') or
    RegValueExists(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'BiliLyrics');
end;
