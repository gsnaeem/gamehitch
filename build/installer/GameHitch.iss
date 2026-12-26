; GameHitch installer (Inno Setup 6). Compiled by build\package.ps1, which passes:
;   /DAppVersion=<x.y.z>  /DFileVersion=<x.y.z.0>  /DPayloadDir=<folder with GameHitch.exe>  /DOutputDir=<dist folder>
; Per-machine install into Program Files. Setup needs administrator rights once; GameHitch itself never runs elevated.
;
; Security notes (keep these true when editing):
;   - Nothing here loosens folder permissions. Program Files gives ordinary users read and execute only, so
;     GameHitch.exe and PresentMon.exe stay writable by administrators only.
;   - Recording permission is the "Performance Log Users" group, added by SID (S-1-5-32-559), for the account that
;     started Setup. See the [Code] section.

#ifndef AppVersion
  #define AppVersion "0.0.0-dev"
#endif
#ifndef FileVersion
  #define FileVersion "0.0.0.0"
#endif
#ifndef PayloadDir
  #define PayloadDir "..\..\dist\app"
#endif
#ifndef OutputDir
  #define OutputDir "..\..\dist"
#endif

[Setup]
; Stable identity: Apps & features, upgrades and uninstall all match on this. Never change it.
AppId={{4439C736-B3DF-48C4-9681-3955506F5701}
AppName=GameHitch
AppVersion={#AppVersion}
AppVerName=GameHitch {#AppVersion}
AppPublisher=GameHitch
AppComments=Records frame timing for your games and explains what limits it.
VersionInfoVersion={#FileVersion}
VersionInfoProductVersion={#FileVersion}
VersionInfoDescription=GameHitch installer

; Program Files, once, for everyone on the PC. Setup asks for administrator rights; the install folder is not changeable
; in the wizard so an upgrade always lands in the same place.
DefaultDirName={autopf}\GameHitch
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=admin
CreateAppDir=yes

; 64-bit only, Windows 10 version 1809 (build 17763) or later.
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763

; Apps & features entry.
UninstallDisplayName=GameHitch
UninstallDisplayIcon={app}\GameHitch.exe
UninstallFilesDir={app}

OutputDir={#OutputDir}
OutputBaseFilename=GameHitch-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\..\src\GameHitch.App\GameHitch.ico
DisableWelcomePage=no
ShowLanguageDialog=no

; Running copies: Setup asks the user to close GameHitch. Restart Manager sends a normal close request, so the app
; shuts down through its own window-close path. Setup never force-kills the app (CloseApplications=force is not used), and
; it does not restart it afterwards, so nothing runs as an administrator because of Setup. Known gap: the elevated
; capture helper has no window, so it is not sent a close request; it exits by itself when the main app exits.
; "GameHitch.exe --mcp" (the server an AI app starts) holds no mutex and has no window to ask, so Setup and the
; uninstaller end it themselves (StopMcpServers) before Restart Manager looks for running copies. It only reads
; recordings, so nothing is lost; the AI app starts it again when it next needs it.
; The mutex check below comes first: while GameHitch runs, Setup and the uninstaller ask the user to quit it, and a
; silent run with message boxes suppressed stops instead of closing it.
CloseApplications=yes
CloseApplicationsFilter=*.exe
RestartApplications=no
; The app holds this mutex for its whole life (src\GameHitch.Platform\SingleInstance: Local\GameHitch.instance).
; A name without a prefix is looked up in the same session, which is the same namespace.
AppMutex=GameHitch.instance,GameBench.instance

#if FileExists(SourcePath + "..\..\LICENSE")
LicenseFile=..\..\LICENSE
#endif

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; Flags: unchecked
Name: "autostart"; Description: "Start GameHitch with &Windows (in the background, no window)"; Check: not IsUpgrade

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "Permissions.ps1"; DestDir: "{app}\installer"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\GameHitch"; Filename: "{app}\GameHitch.exe"; WorkingDir: "{app}"; Comment: "Records frame timing for your games"
Name: "{autodesktop}\GameHitch"; Filename: "{app}\GameHitch.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Code]
const
  PerfLogUsersSid = 'S-1-5-32-559';                                   // "Performance Log Users", any language
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';           // same value the app's own toggle writes
  StateKey = 'SOFTWARE\GameHitch\Installer';                         // HKLM: what this installer did, for uninstall
  ProbeKey = 'Software\GameHitch\SetupProbe';                        // temporary, see DetermineOriginalUserSid
  ProfileListKey = 'SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\';
  OldPerUserUninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\GameHitch';

var
  OwnerSid: string;         // SID of the user who started Setup; '' when it could not be determined
  Upgrading: Boolean;       // IsUpgrade() as it was before this run wrote anything
  OwnerProfile: string;     // that user's profile folder, '' when unknown
  PermissionAdded: Boolean; // setup added the user to the group just now
  WipeData: Boolean;        // uninstall only: the user agreed to delete recordings and settings

// True when this installer has already set GameHitch up. The app's own "Start with Windows" switch owns that choice from
// then on, so an upgrade neither offers the task nor touches the value.
function IsUpgrade(): Boolean;
begin
  Result := RegKeyExists(HKEY_LOCAL_MACHINE, StateKey);
end;

procedure InitializeWizard();
begin
  if not IsUpgrade() then
    CreateOutputMsgPage(wpWelcome, 'Recording permission',
      'Setup asks Windows for this once, so GameHitch does not have to ask every time.',
      'GameHitch measures how smoothly your games run by reading frame timing from Windows. Setup adds your account to ' +
      'the Windows group "Performance Log Users", which lets GameHitch read it without an administrator prompt.' + #13#10#13#10 +
      'This takes effect after you sign out of Windows and back in. Until then, GameHitch can ask for permission when ' +
      'you want to record.' + #13#10#13#10 +
      'GameHitch adds nothing to your games and does not change their files. Uninstalling removes the permission again.');
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpFinished) and PermissionAdded then
    WizardForm.FinishedLabel.Caption := WizardForm.FinishedLabel.Caption + #13#10#13#10 +
      'Sign out of Windows and back in when it suits you. After that, GameHitch can record without asking for permission.';
end;

function AppExe(): string;
begin
  Result := ExpandConstant('{app}\GameHitch.exe');
end;

function ProfileFolderFor(const Sid: string): string;
begin
  Result := '';
  if Sid = '' then Exit;
  if not RegQueryStringValue(HKEY_LOCAL_MACHINE, ProfileListKey + Sid, 'ProfileImagePath', Result) then Result := '';
  if (Result <> '') and (not DirExists(Result)) then Result := '';
end;

// Finds the account that started Setup. With a UAC prompt where an administrator's password was typed, the elevated
// process belongs to that administrator, so {username} is the wrong answer; this is the right one:
//   1. A child started with the non-elevated credentials of the user who started Setup (runasoriginaluser) writes a
//      random nonce into that user's HKCU.
//   2. The elevated installer looks through HKEY_USERS for the hive holding that nonce. Hives are loaded while the
//      user is logged on, and that user is, by definition, logged on.
// Limit: if Setup was started from an already-elevated process ("Run as administrator"), Windows gives no original
// credentials, so the probe lands in the elevated account's own hive. That account is then the one found.
function DetermineOriginalUserSid(): string;
var
  Names: TArrayOfString;
  i: Integer;
  Rc: Integer;
  Nonce, Found: string;
begin
  Result := '';
  Nonce := GetDateTimeString('yyyymmddhhnnsszzz', '-', ':') + '-' + IntToStr(Random(1000000000)) + '-' + IntToStr(Random(1000000000));
  try
    ExecAsOriginalUser(ExpandConstant('{sys}\reg.exe'),
      'add "HKCU\' + ProbeKey + '" /v Nonce /d ' + Nonce + ' /f', '', SW_HIDE, ewWaitUntilTerminated, Rc);
  except
    Log('Original-user probe raised an exception; the user cannot be determined.');
    Exit;
  end;
  if RegGetSubkeyNames(HKEY_USERS, '', Names) then
    for i := 0 to GetArrayLength(Names) - 1 do
      if (Names[i] <> '') and (Names[i] <> '.DEFAULT') and (Pos('_Classes', Names[i]) = 0) then
        if RegQueryStringValue(HKEY_USERS, Names[i] + '\' + ProbeKey, 'Nonce', Found) and (Found = Nonce) then
          Result := Names[i];
  if Result <> '' then
  begin
    RegDeleteKeyIncludingSubkeys(HKEY_USERS, Result + '\' + ProbeKey);
    RegDeleteKeyIfEmpty(HKEY_USERS, Result + '\Software\GameHitch');
  end;
end;

// Ends the installed copy's "--mcp" servers, and only those: same exe path, started with --mcp. The app itself and its
// capture helper are never touched. A failure is only logged: Restart Manager still handles files in use.
procedure StopMcpServers();
var
  Rc: Integer;
  Exe: string;
begin
  Exe := AppExe();
  if not FileExists(Exe) then Exit;
  StringChangeEx(Exe, '''', '''''', True);
  if Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
          '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "Get-CimInstance Win32_Process -Filter \"Name=''GameHitch.exe''\" | ' +
          'Where-Object { $_.ExecutablePath -eq ''' + Exe + ''' -and $_.CommandLine -match ''\s--mcp\s*$'' } | ' +
          'ForEach-Object { Stop-Process -Id $_.ProcessId -Force; Wait-Process -Id $_.ProcessId -Timeout 10 -ErrorAction SilentlyContinue }"',
          '', SW_HIDE, ewWaitUntilTerminated, Rc) then
    Log('Stopping MCP servers: exit code ' + IntToStr(Rc))
  else
    Log('Could not run the step that stops MCP servers.');
end;

// Called before Setup looks for files in use, and after the check that GameHitch itself is closed.
function PrepareToInstall(var NeedsRestart: Boolean): string;
begin
  Result := '';
  StopMcpServers();
end;

// Runs Permissions.ps1 (elevated, already in {app}\installer). Returns its exit code, or -1 if it could not start.
function RunPermissionsHelper(const Action, Sid: string): Integer;
var
  Rc: Integer;
begin
  Result := -1;
  if Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
          '-NoProfile -ExecutionPolicy Bypass -File "' + ExpandConstant('{app}\installer\Permissions.ps1') +
          '" -Action ' + Action + ' -Sid ' + Sid, '', SW_HIDE, ewWaitUntilTerminated, Rc) then
    Result := Rc;
end;

// Removes what the old per-user installer (%LOCALAPPDATA%\Programs\GameHitch, from the 0.1.x script) left behind:
// its program copy, its two shortcuts and its HKCU uninstall entry. It NEVER touches %LOCALAPPDATA%\GameHitch,
// where recordings and settings live. If the old owner cannot be determined, the old copy is left alone and
// the user is told in the installer log.
procedure RemoveOldPerUserInstall();
begin
  if OwnerProfile = '' then
  begin
    Log('Old per-user GameHitch (if any) not removed: profile unknown.');
    Exit;
  end;
  DelTree(OwnerProfile + '\AppData\Local\Programs\GameHitch', True, True, True);
  DeleteFile(OwnerProfile + '\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\GameHitch.lnk');
  DeleteFile(OwnerProfile + '\Desktop\GameHitch.lnk');
  RegDeleteKeyIncludingSubkeys(HKEY_USERS, OwnerSid + '\' + OldPerUserUninstallKey);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Rc: Integer;
begin
  if CurStep = ssInstall then
  begin
    Upgrading := IsUpgrade();
    OwnerSid := DetermineOriginalUserSid();
    OwnerProfile := ProfileFolderFor(OwnerSid);
    if OwnerSid = '' then
      Log('The account that started Setup could not be determined: no recording permission and no autostart will be set.');
    RemoveOldPerUserInstall();
  end;

  if CurStep = ssPostInstall then
  begin
    if OwnerSid <> '' then
    begin
      // Recording permission. Exit 0 = added now (remember it, so uninstall removes only what we added);
      // exit 3 = already a member (leave the record alone).
      Rc := RunPermissionsHelper('Add', OwnerSid);
      PermissionAdded := Rc = 0;
      if Rc = 0 then RegWriteStringValue(HKEY_LOCAL_MACHINE, StateKey, 'AddedPerfLogSid', OwnerSid);
      if Rc = 1 then Log('Could not add the user to Performance Log Users; see ' + ExpandConstant('{commonappdata}') + '\GameHitch\installer.log');

      // Autostart, written for the ORIGINAL user's hive, not the elevated account's.
      if (not Upgrading) and WizardIsTaskSelected('autostart') then
        RegWriteStringValue(HKEY_USERS, OwnerSid + '\' + RunKey, 'GameHitch', '"' + AppExe() + '" --background');

      RegWriteStringValue(HKEY_LOCAL_MACHINE, StateKey, 'OwnerSid', OwnerSid);
    end;

    // Start GameHitch for the original user, not elevated. Not in silent installs (the test script relies on that).
    if not WizardSilent() then
      ExecAsOriginalUser(AppExe(), '', ExpandConstant('{app}'), SW_SHOWNORMAL, ewNoWait, Rc);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Sid, Added: string;
  Rc: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    StopMcpServers();
    RegQueryStringValue(HKEY_LOCAL_MACHINE, StateKey, 'OwnerSid', Sid);
    RegQueryStringValue(HKEY_LOCAL_MACHINE, StateKey, 'AddedPerfLogSid', Added);
    if Sid <> '' then RegDeleteValue(HKEY_USERS, Sid + '\' + RunKey, 'GameHitch');
    if Added <> '' then
    begin
      // Only if setup added the membership. Exit 3 (not a member any more) is fine.
      Rc := RunPermissionsHelper('Remove', Added);
      if Rc = 0 then RegDeleteValue(HKEY_LOCAL_MACHINE, StateKey, 'AddedPerfLogSid');
    end;

    // Recordings and settings are kept unless the user says otherwise. Silent uninstalls keep them.
    WipeData := False;
    OwnerProfile := ProfileFolderFor(Sid);
    if (OwnerProfile <> '') and (not UninstallSilent()) then
      WipeData := MsgBox('Also delete your GameHitch recordings and settings?' + #13#10 + #13#10 +
                         'They are in ' + OwnerProfile + '\AppData\Local\GameHitch.' + #13#10 +
                         'Choose No to keep them.',
                         mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
  end;

  if CurUninstallStep = usPostUninstall then
  begin
    if WipeData then DelTree(OwnerProfile + '\AppData\Local\GameHitch', True, True, True);
    RegDeleteKeyIncludingSubkeys(HKEY_LOCAL_MACHINE, StateKey);
    RegDeleteKeyIfEmpty(HKEY_LOCAL_MACHINE, 'SOFTWARE\GameHitch');
  end;
end;
