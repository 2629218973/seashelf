; SeaShelf per-user, self-contained Windows installer.
#ifndef AppVersion
  #error Pass AppVersion to ISCC, or run scripts/Publish.ps1.
#endif
#ifndef StageDir
  #error Pass StageDir to ISCC, or run scripts/Publish.ps1.
#endif
#ifndef LanguageFile
  #define LanguageFile "compiler:Default.isl"
#endif

[Setup]
AppId=SeaShelf
AppName=海上书架
AppVersion={#AppVersion}
AppPublisher=SeaShelf
AppMutex=Global\SeaShelf.SingleInstance
DefaultDirName={localappdata}\Programs\SeaShelf
DefaultGroupName=海上书架
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\SeaShelf.exe
OutputBaseFilename=SeaShelf-Setup-{#AppVersion}
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "chinesesimplified"; MessagesFile: "{#LanguageFile}"

[Files]
Source: "{#StageDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\海上书架"; Filename: "{app}\SeaShelf.exe"; WorkingDir: "{app}"
Name: "{userdesktop}\海上书架"; Filename: "{app}\SeaShelf.exe"; WorkingDir: "{app}"

[Run]
Filename: "{app}\SeaShelf.exe"; Description: "启动海上书架"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataFolder: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    DataFolder := ExpandConstant('{localappdata}\SeaShelf');
    if DirExists(DataFolder) and (not UninstallSilent) then
      if MsgBox('同时删除媒体库、配置、日志和备份吗？原始媒体文件将保留。',
          mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        if not DelTree(DataFolder, True, True, True) then
          MsgBox('未能删除全部应用数据。目录：' + DataFolder, mbError, MB_OK);
  end;
end;
