; BiliLyrics Windows 安装脚本 (Inno Setup 6+)
; 特性：
; 1. 无需管理员权限 (PrivilegesRequired=lowest)，不弹 UAC
; 2. 智能默认路径：优先探测非系统盘 (D/E/F...)，默认推荐 D:\BiliLyrics，仅单盘电脑回退到 LocalAppData
; 3. 显式展示目录选择页，且提示所有设置与缓存均保存在安装目录，不占 C 盘
; 4. 升级安装自动沿用上次安装目录 (UsePreviousAppDir=yes)
; 5. 卸载时询问是否删除歌词缓存与设置，默认保留

#define MyAppName "BiliLyrics"
#define MyAppVersion "0.3.0"
#define MyAppPublisher "BiliLyrics"
#define MyAppURL "https://github.com/xhy214/BiliLyrics"
#define MyAppExeName "BiliLyrics.exe"

[Setup]
AppId={{8D7E42B1-9C35-4F18-9F8A-6F0B3A7E9D21}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
DefaultDirName={code:GetDefaultInstallDir}
UsePreviousAppDir=yes
DisableDirPage=no
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\dist\installer
OutputBaseFilename=BiliLyrics-Setup-{#MyAppVersion}
SetupIconFile=..\src\BiliLyrics\Assets\BiliLyrics.ico
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务:"; Flags: unchecked

[Files]
Source: "..\dist\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "立即运行 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[Code]
function GetDriveTypeW(lpRootPathName: string): UINT;
  external 'GetDriveTypeW@kernel32.dll stdcall';

const
  DRIVE_FIXED = 3;

function GetDefaultInstallDir(Param: string): string;
var
  DriveLetter: Char;
  RootPath: string;
begin
  { 优先探测非系统盘 (D..Z) 中的第一个本地固定磁盘 }
  for DriveLetter := 'D' to 'Z' do
  begin
    RootPath := DriveLetter + ':\';
    if GetDriveTypeW(RootPath) = DRIVE_FIXED then
    begin
      Result := RootPath + '{#MyAppName}';
      Exit;
    end;
  end;

  { 纯单盘电脑回退到当前用户可写目录 }
  Result := ExpandConstant('{localappdata}\Programs\{#MyAppName}');
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  DirPath: string;
  TestFile: string;
begin
  Result := True;
  if CurPageID = wpSelectDir then
  begin
    DirPath := WizardDirValue;
    if Pos(Uppercase(ExpandConstant('{pf}')), Uppercase(DirPath)) = 1 then
    begin
      MsgBox('Program Files 目录需要管理员权限，无法直接保存设置与歌词缓存。' + #13#10 +
             '建议选择其他目录（例如 D:\BiliLyrics）。', mbInformation, MB_OK);
      Result := False;
      Exit;
    end;

    if DirExists(DirPath) then
    begin
      TestFile := AddBackslash(DirPath) + '.bililyrics_write_test';
      if SaveStringToFile(TestFile, 'ok', False) then
      begin
        DeleteFile(TestFile);
      end
      else
      begin
        MsgBox('所选目录没有写入权限，请选择其他目录（例如 D:\BiliLyrics）。', mbError, MB_OK);
        Result := False;
      end;
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: string;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    DataDir := ExpandConstant('{app}\data');
    if DirExists(DataDir) then
    begin
      if MsgBox('是否同时删除歌词缓存与个人设置？' + #13#10 +
                '选择“否”将保留 data 文件夹，方便以后重装直接恢复。',
                mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        DelTree(DataDir, True, True, True);
      end;
    end;
  end;
end;
