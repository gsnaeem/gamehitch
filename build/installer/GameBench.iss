; GameBench installer (Inno Setup 6). Compiled by build\package.ps1, which passes:
;   /DAppVersion=<x.y.z>  /DFileVersion=<x.y.z.0>  /DPayloadDir=<folder with GameBench.exe>  /DOutputDir=<dist folder>
; Per-machine install into Program Files. Setup needs administrator rights once; GameBench itself never runs elevated.
;
; Security notes (keep these true when editing):
;   - Nothing here loosens folder permissions. Program Files gives ordinary users read and execute only, so
;     GameBench.exe and PresentMon.exe stay writable by administrators only.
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
AppId={{65061223-569B-4619-BA44-1C3491CB9D92}
AppName=GameBench
AppVersion={#AppVersion}
AppVerName=GameBench {#AppVersion}
AppPublisher=GameBench
AppComments=Records frame timing for your games and explains what limits it.
VersionInfoVersion={#FileVersion}
VersionInfoProductVersion={#FileVersion}
VersionInfoDescription=GameBench installer

; Program Files, once, for everyone on the PC. Setup asks for administrator rights; the install folder is not changeable
; in the wizard so an upgrade always lands in the same place.
DefaultDirName={autopf}\GameBench
DisableDirPage=yes
DefaultGroupName=GameBench
DisableProgramGroupPage=yes
PrivilegesRequired=admin
CreateAppDir=yes

; 64-bit only, Windows 10 version 1809 (build 17763) or later.
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763

; Apps & features entry.
UninstallDisplayName=GameBench
UninstallDisplayIcon={app}\GameBench.exe
UninstallFilesDir={app}

OutputDir={#OutputDir}
OutputBaseFilename=GameBench-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; No .ico is in the repository yet. Add SetupIconFile=... here when there is one.
DisableWelcomePage=no
ShowLanguageDialog=no

; Running copies: Setup asks the user to close GameBench. Restart Manager sends a normal close request, so the app
; shuts down through its own window-close path. Setup never force-kills it (CloseApplications=force is not used), and
; it does not restart it afterwards, so nothing runs as an administrator because of Setup. Known gap: the elevated
; capture helper has no window, so it is not sent a close request; it exits by itself when the main app exits.
; In a silent install, Setup closes the app without asking: run silent upgrades only when nothing is recording.
CloseApplications=yes
CloseApplicationsFilter=*.exe
RestartApplications=no
; The app holds this mutex for its whole life (src\GameBench.Platform\SingleInstance: Local\GameBench.instance).
; A name without a prefix is looked up in the same session, which is the same namespace.
AppMutex=GameBench.instance

#if FileExists("..\..\LICENSE")
LicenseFile=..\..\LICENSE
#endif

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; Flags: unchecked
Name: "autostart"; Description: "Start GameBench with &Windows (in the background, no window)"; Flags: checkedonce

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "Permissions.ps1"; DestDir: "{app}\installer"; Flags: ignoreversion

[Icons]
Name: "{group}\GameBench"; Filename: "{app}\GameBench.exe"; WorkingDir: "{app}"; Comment: "Records frame timing for your games"
Name: "{autodesktop}\GameBench"; Filename: "{app}\GameBench.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Code]
const
  PerfLogUsersSid = 'S-1-5-32-559';                                   // "Performance Log Users", any language
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';           // same value the app's own toggle writes
  StateKey = 'SOFTWARE\GameBench\Installer';                         // HKLM: what this installer did, for uninstall
  ProbeKey = 'Software\GameBench\SetupProbe';                        // temporary, see DetermineOriginalUserSid
  ProfileListKey = 'SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\';
  OldPerUserUninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\GameBench';

var
  OwnerSid: string;         // SID of the user who started Setup; '' when it could not be determined
  OwnerProfile: string;     // that user's profile folder, '' when unknown
  WipeData: Boolean;        // uninstall only: the user agreed to delete recordings and settings

function AppExe(): string;
begin
  Result := ExpandConstant('{app}\GameBench.exe');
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
  Randomize;
  Nonce := IntToStr(Random(1000000000)) + '-' + IntToStr(Random(1000000000));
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
    RegDeleteKeyIfEmpty(HKEY_USERS, Result + '\Software\GameBench');
  end;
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

// Removes what the old per-user installer (%LOCALAPPDATA%\Programs\GameBench, from the 0.1.x script) left behind:
// its program copy, its two shortcuts and its HKCU uninstall entry. It NEVER touches %LOCALAPPDATA%\GameBench,
// where recordings and settings live. If the old owner cannot be determined, the old copy is left alone and
// the user is told in the installer log.
procedure RemoveOldPerUserInstall();
begin
  if OwnerProfile = '' then
  begin
    Log('Old per-user GameBench (if any) not removed: profile unknown.');
    Exit;
  end;
  DelTree(OwnerProfile + '\AppData\Local\Programs\GameBench', True, True, True);
  DeleteFile(OwnerProfile + '\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\GameBench.lnk');
  DeleteFile(OwnerProfile + '\Desktop\GameBench.lnk');
  RegDeleteKeyIncludingSubkeys(HKEY_USERS, OwnerSid + '\' + OldPerUserUninstallKey);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Rc: Integer;
begin
  if CurStep = ssInstall then
  begin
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
      if Rc = 0 then RegWriteStringValue(HKEY_LOCAL_MACHINE, StateKey, 'AddedPerfLogSid', OwnerSid);
      if Rc = 1 then Log('Could not add the user to Performance Log Users; see ' + ExpandConstant('{commonappdata}') + '\GameBench\installer.log');

      // Autostart, written for the ORIGINAL user's hive, not the elevated account's.
      if IsTaskSelected('autostart') then
        RegWriteStringValue(HKEY_USERS, OwnerSid + '\' + RunKey, 'GameBench', '"' + AppExe() + '" --background')
      else
        RegDeleteValue(HKEY_USERS, OwnerSid + '\' + RunKey, 'GameBench');

      RegWriteStringValue(HKEY_LOCAL_MACHINE, StateKey, 'OwnerSid', OwnerSid);
    end;

    // Start GameBench for the original user, not elevated. Not in silent installs (the test script relies on that).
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
    RegQueryStringValue(HKEY_LOCAL_MACHINE, StateKey, 'OwnerSid', Sid);
    RegQueryStringValue(HKEY_LOCAL_MACHINE, StateKey, 'AddedPerfLogSid', Added);
    if Sid <> '' then RegDeleteValue(HKEY_USERS, Sid + '\' + RunKey, 'GameBench');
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
      WipeData := MsgBox('Also delete your GameBench recordings and settings?' + #13#10 + #13#10 +
                         'They are in ' + OwnerProfile + '\AppData\Local\GameBench.' + #13#10 +
                         'Choose No to keep them.',
                         mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
  end;

  if CurUninstallStep = usPostUninstall then
  begin
    if WipeData then DelTree(OwnerProfile + '\AppData\Local\GameBench', True, True, True);
    RegDeleteKeyIncludingSubkeys(HKEY_LOCAL_MACHINE, StateKey);
    RegDeleteKeyIfEmpty(HKEY_LOCAL_MACHINE, 'SOFTWARE\GameBench');
  end;
end;
