#ifndef AppVersion
  #error Запустите installer\build.ps1 для сборки релиза.
#endif
#define AppName "CatLu IPTV"
#define AppGuid "613B55C6-0CA0-4642-83A2-940097CA42EA"

[Setup]
AppId={{{#AppGuid}}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=CatLu
AppPublisherURL=https://github.com/Maksimasz/CatLuIPTV
DefaultDirName={localappdata}\Programs\CatLu IPTV
UsePreviousAppDir=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
DisableProgramGroupPage=yes
AllowNoIcons=yes
UninstallDisplayIcon={app}\CatLu IPTV.exe
SetupIconFile=..\IptvPlayer\Assets\catlu.ico
OutputDir=..\release\{#AppVersion}
OutputBaseFilename=CatLu-IPTV-{#AppVersion}-Setup-x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать значок на рабочем столе"; GroupDescription: "Ярлыки:"; Flags: unchecked

[Files]
Source: "..\release\{#AppVersion}\app\*"; DestDir: "{app}"; Excludes: "player-settings.json,resurses\*,updates\*"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\CatLu IPTV"; Filename: "{app}\CatLu IPTV.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\CatLu IPTV"; Filename: "{app}\CatLu IPTV.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\CatLu IPTV.exe"; Description: "Запустить CatLu IPTV"; Flags: nowait postinstall skipifsilent

[CustomMessages]
russian.InstallMode=Режим установки
russian.InstallModeDescription=На этом компьютере уже установлен CatLu IPTV.
russian.InstallModePrompt=Выберите, как установить новую версию. Настройки, плейлисты и программа передач сохраняются.
russian.InstallModeUpdate=Обновить установленную версию
russian.InstallModeReinstall=Удалить установленную версию и установить заново
russian.RemovePreviousFailed=Не удалось удалить предыдущую версию CatLu IPTV. Повторите попытку или выберите режим обновления.
english.InstallMode=Installation mode
english.InstallModeDescription=CatLu IPTV is already installed on this computer.
english.InstallModePrompt=Choose how to install the new version. Settings, playlists and programme data are preserved.
english.InstallModeUpdate=Update the installed version
english.InstallModeReinstall=Uninstall the installed version and reinstall
english.RemovePreviousFailed=Could not uninstall the previous version of CatLu IPTV. Try again or choose update mode.

[Code]
const
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{{#AppGuid}}_is1';

var
  ModePage: TInputOptionWizardPage;
  UninstallCommand: String;

procedure InitializeWizard;
var
  I: Integer;
begin
  if WizardSilent then
    Exit;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), '/UPDATE') = 0 then
      Exit;
  if not RegQueryStringValue(HKCU, UninstallKey, 'UninstallString', UninstallCommand) or
     (UninstallCommand = '') then
    Exit;

  ModePage := CreateInputOptionPage(wpWelcome, CustomMessage('InstallMode'),
    CustomMessage('InstallModeDescription'), CustomMessage('InstallModePrompt'), True, False);
  ModePage.Add(CustomMessage('InstallModeUpdate'));
  ModePage.Add(CustomMessage('InstallModeReinstall'));
  ModePage.SelectedValueIndex := 0;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ExitCode: Integer;
begin
  Result := '';
  if ModePage = nil then
    Exit;
  if ModePage.SelectedValueIndex <> 1 then
    Exit;
  if not RegKeyExists(HKCU, UninstallKey) then
    Exit;

  if not Exec('>', UninstallCommand + ' /SILENT /NORESTART', '', SW_SHOWNORMAL,
      ewWaitUntilTerminated, ExitCode) then
  begin
    Log('Could not start the previous uninstaller: ' + SysErrorMessage(ExitCode));
    Result := CustomMessage('RemovePreviousFailed');
  end
  else if (ExitCode <> 0) or RegKeyExists(HKCU, UninstallKey) then
  begin
    Log('Previous uninstaller exit code: ' + IntToStr(ExitCode));
    Result := CustomMessage('RemovePreviousFailed');
  end;
end;
