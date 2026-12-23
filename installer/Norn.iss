; Norn's installer (design: "Installing"), built with Inno Setup 6:
;   iscc installer\Norn.iss /DAppVersion=1.2.3 /DSourceDir=..\out\app
; It installs for the current user only (no admin prompt) into %LOCALAPPDATA%\Programs\Norn.
; Upgrades quit a running Norn first and start it again afterwards; uninstalling runs
; "Norn.exe --uninstall" so Norn takes back what it registered itself (notifications, start at
; sign-in), and offers to delete the user's data too.

#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\out\app"
#endif
#ifndef OutputDir
  #define OutputDir "..\out\installer"
#endif

[Setup]
; Never change: Windows (and WinGet) know the installed Norn by it.
AppId={{392F1061-661F-4601-A2EC-0849D3EBACD9}
AppName=Norn
AppVersion={#AppVersion}
AppVerName=Norn {#AppVersion}
AppPublisher=Kevin Burdett
AppPublisherURL=https://github.com/kburdett/norn
AppSupportURL=https://github.com/kburdett/norn/issues
AppUpdatesURL=https://github.com/kburdett/norn/releases
VersionInfoVersion={#AppVersion}
PrivilegesRequired=lowest
DefaultDirName={autopf}\Norn
DisableDirPage=yes
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#OutputDir}
OutputBaseFilename=Norn-{#AppVersion}-setup-x64
SetupIconFile=..\src\Norn.App\Assets\Norn.ico
UninstallDisplayIcon={app}\Norn.exe
UninstallDisplayName=Norn
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
; Norn is quit with --quit (below); the Restart Manager is the fallback for anything left open.
CloseApplications=yes
RestartApplications=no

[Tasks]
Name: desktopicon; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
; A clean copy each time: no files left over from an older version.
Type: filesandordirs; Name: "{app}\*"

[UninstallDelete]
; Inno leaves the folder itself when an upgrade found it already there.
Type: dirifempty; Name: "{app}"

[Files]
Source: "{#SourceDir}\*"; Excludes: "*.pdb"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Norn"; Filename: "{app}\Norn.exe"
Name: "{autodesktop}\Norn"; Filename: "{app}\Norn.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Norn.exe"; Description: "{cm:LaunchProgram,Norn}"; Flags: nowait postinstall skipifsilent

[Code]
var
  WasRunning: Boolean;
  DeleteData: Boolean;

function NornPath(): String;
begin
  Result := ExpandConstant('{app}\Norn.exe');
end;

{ Whether this copy of Norn is running (any session of this user). }
function NornRunning(): Boolean;
var
  Locator, Service, Processes: Variant;
  Path: String;
begin
  Result := False;
  if not FileExists(NornPath()) then Exit;
  Path := NornPath();
  StringChangeEx(Path, '\', '\\', True);
  StringChangeEx(Path, '''', '\''', True);
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('.', 'root\CIMV2');
    Processes := Service.ExecQuery('SELECT ProcessId FROM Win32_Process WHERE ExecutablePath = ''' + Path + '''');
    Result := Processes.Count > 0;
  except
    Result := False;
  end;
end;

{ Asks a running Norn to quit (it finishes what it's doing first), and waits up to 10 seconds. }
procedure QuitNorn();
var
  Code, Tries: Integer;
begin
  if not NornRunning() then Exit;
  Exec(NornPath(), '--quit', '', SW_HIDE, ewWaitUntilTerminated, Code);
  for Tries := 1 to 50 do
  begin
    if not NornRunning() then Exit;
    Sleep(200);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  WasRunning := NornRunning();
  QuitNorn();
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  { A silent upgrade (winget upgrade) puts Norn back as it was: running, in the tray. An update from
    within Norn passes /REOPEN=1, since the user was looking at it: its window opens again. }
  if (CurStep = ssPostInstall) and WizardSilent() then
  begin
    if ExpandConstant('{param:REOPEN|0}') = '1' then
      Exec(NornPath(), '', '', SW_SHOWNORMAL, ewNoWait, Code)
    else if WasRunning then
      Exec(NornPath(), '--background', '', SW_SHOWNORMAL, ewNoWait, Code);
  end;
end;

{ Asked once the user has confirmed removing Norn; a silent uninstall (winget) keeps the data. }
procedure AskAboutData();
begin
  DeleteData := False;
  if not UninstallSilent() then
    DeleteData := MsgBox('Also delete your Norn data from this computer?' + #13#10#13#10
      + 'This deletes Norn''s copy of your tasks, its settings, and your saved account passwords. '
      + 'Your tasks on your server aren''t affected, but changes Norn hasn''t synced yet are lost.' + #13#10#13#10
      + 'Choose No to keep them, for example to reinstall later.',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Code: Integer;
  Arguments: String;
begin
  if CurUninstallStep <> usUninstall then Exit;
  AskAboutData();
  QuitNorn();
  Arguments := '--uninstall';
  if DeleteData then Arguments := Arguments + ' --delete-data';
  Exec(NornPath(), Arguments, '', SW_HIDE, ewWaitUntilTerminated, Code);
end;
