#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif

#define AppName "PCPulse"
#define AppPublisher "rkfsociety"
#define AppURL "https://github.com/rkfsociety/PCPulse"
#define AppExeName "PCPulse.exe"

[Setup]
AppId={{7E4B6C9A-21F4-4B53-8B9A-3A4F1C9E2D10}
AppName={#AppName}
AppVersion={#AppVersion}
VersionInfoVersion={#AppVersion}.0
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}/issues
AppUpdatesURL={#AppURL}/releases/latest
DefaultDirName={localappdata}\Programs\PCPulse
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\{#AppExeName}
SetupIconFile=..\src\PCPulse.App\Assets\PCPulse.ico
OutputDir=..\dist
OutputBaseFilename=PCPulse-Setup-x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
CloseApplicationsFilter={#AppExeName}
RestartApplications=no
UsePreviousAppDir=yes

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "autostart"; Description: "{cm:AutoStart}"; Flags: unchecked

[CustomMessages]
english.AutoStart=Start PCPulse when I sign in
russian.AutoStart=Запускать PCPulse при входе в систему
english.DeleteData=Delete PCPulse settings, installed modules and user data? Choose No to keep them.
russian.DeleteData=Удалить настройки, установленные модули и пользовательские данные PCPulse? Выберите «Нет», чтобы сохранить их.

[Files]
Source: "..\publish\win-x64\{#AppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "pcpulse-install.ini"; DestDir: "{app}"; Flags: ignoreversion

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "PCPulse"; ValueData: """{app}\{#AppExeName}"""; Tasks: autostart; Flags: uninsdeletevalue

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(AppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
var
  RemoveUserData: Boolean;

function InitializeUninstall(): Boolean;
begin
  Result := True;
  RemoveUserData := False;
  if not UninstallSilent then
    RemoveUserData := MsgBox(CustomMessage('DeleteData'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep = usPostUninstall) and RemoveUserData then
    DelTree(ExpandConstant('{localappdata}\PCPulse'), True, True, True);
end;

function PrepareToInstall(var NeedsRestart: Boolean): string;
var
  RegisteredDir: string;
  SameInstallation: Boolean;
begin
  Result := '';
  if not FileExists(ExpandConstant('{app}\PCPulse.exe')) then
    Exit;
  SameInstallation := RegQueryStringValue(HKCU,
    'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7E4B6C9A-21F4-4B53-8B9A-3A4F1C9E2D10}_is1',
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
