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
Root: HKCU; Subkey: "Software\BiliLyrics"; ValueType: none; Flags: uninsdeletekeyifempty
Root: HKCU; Subkey: "Software\BiliLyrics"; ValueType: dword; ValueName: "Installed"; ValueData: "1"; Flags: uninsdeletevalue

[Run]
Filename: "{app}\BiliLyrics.exe"; Flags: nowait skipifsilent; Description: "启动 BiliLyrics"

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  AppKey = 'Software\BiliLyrics';

var
  RegisterAutostart: Boolean;

function InitializeSetup: Boolean;
begin
  RegisterAutostart := not RegValueExists(HKCU, AppKey, 'Installed') or
    RegValueExists(HKCU, RunKey, 'BiliLyrics');
  Result := True;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and RegisterAutostart then
  begin
    if not RegWriteStringValue(HKCU, RunKey, 'BiliLyrics', ExpandConstant('"{app}\BiliLyrics.exe" --autostart')) then
      RaiseException('无法登记 BiliLyrics 的自启动项。');
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Registered: String;
begin
  if (CurUninstallStep = usUninstall) and
      RegQueryStringValue(HKCU, RunKey, 'BiliLyrics', Registered) and
      (CompareText(Registered, ExpandConstant('"{app}\BiliLyrics.exe" --autostart')) = 0) then
    RegDeleteValue(HKCU, RunKey, 'BiliLyrics');
end;
