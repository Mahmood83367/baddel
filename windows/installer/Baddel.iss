; Baddel for Windows: a per-user installer (Inno Setup 6).
;
; Built by windows/scripts/package-installer.ps1 from the same folder that goes into
; the portable ZIP, so both contain exactly the same Baddel.exe:
;   ISCC.exe /DAppVersion=<version> /DSourceDir=<staged folder> /DIconFile=<ico> /DOutputDir=<dist> windows\installer\Baddel.iss
;
; What it does, and does not do:
; - Installs for the current user only, into %LOCALAPPDATA%\Programs\Baddel. It never
;   asks for administrator rights and writes nothing for other users.
; - Adds a Start menu entry and the usual entry in Settings > Apps > Installed apps,
;   from which it can be uninstalled.
; - Offers "Start Baddel when you sign in to Windows" (off unless ticked, or already on).
;   The option is carried out by Baddel itself (Baddel.exe --start-at-sign-in), the same
;   code as the check box in Baddel's Settings, so there is only ever one startup entry.
; - Settings (%APPDATA%\Baddel) are shared with the portable copy and are never removed:
;   not by installing, upgrading or uninstalling. An existing portable copy's settings
;   are therefore used as they are.
; - Uninstalling removes only the files this installer wrote, its Start menu entry, and
;   the startup entry if it starts this installed copy.

#ifndef AppVersion
  #error AppVersion is required
#endif
#ifndef SourceDir
  #error SourceDir is required
#endif
#ifndef OutputDir
  #define OutputDir "."
#endif
#ifndef IconFile
  #error IconFile is required
#endif

[Setup]
; The AppId identifies Baddel across versions, so a newer installer upgrades in place.
AppId={{6F2C8F3A-0B7E-4C55-9A1D-3E5B8C7D2A41}
AppName=Baddel
AppVersion={#AppVersion}
AppVerName=Baddel {#AppVersion}
AppPublisher=Mahmood
AppPublisherURL=https://github.com/Mahmood83367/baddel
AppSupportURL=https://github.com/Mahmood83367/baddel/issues
AppUpdatesURL=https://github.com/Mahmood83367/baddel/releases
AppCopyright=Copyright (c) 2026 Mahmood
VersionInfoVersion={#AppVersion}
DefaultDirName={userpf}\Baddel
DisableDirPage=auto
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir={#OutputDir}
OutputBaseFilename=Baddel-{#AppVersion}-windows-x64-setup
SetupIconFile={#IconFile}
UninstallDisplayIcon={app}\Baddel.exe
UninstallDisplayName=Baddel
LicenseFile={#SourceDir}\LICENSE.txt
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; A running Baddel is asked to close before its files are replaced or removed.
AppMutex=Baddel.SingleInstance
CloseApplications=force
RestartApplications=no
; The start-at-sign-in choice is read from Windows each time (see InitializeWizard),
; not remembered by the installer, so it cannot disagree with Baddel's Settings.
UsePreviousTasks=no

[Tasks]
Name: startatsignin; Description: "Start Baddel when you sign in to Windows"; Flags: unchecked

[Files]
Source: "{#SourceDir}\Baddel.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\shell\baddel.ps1"; DestDir: "{app}\shell"; Flags: ignoreversion
Source: "{#SourceDir}\LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\README.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\SHA256SUMS.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\Baddel"; Filename: "{app}\Baddel.exe"; Comment: "Fix text typed with the wrong keyboard layout"

[Run]
Filename: "{app}\Baddel.exe"; Parameters: "--start-at-sign-in on"; Check: StartAtSignInWanted; Flags: runhidden waituntilterminated
Filename: "{app}\Baddel.exe"; Parameters: "--start-at-sign-in off-if-this-copy"; Check: not StartAtSignInWanted; Flags: runhidden waituntilterminated
Filename: "{app}\Baddel.exe"; Description: "Open Baddel"; Flags: postinstall nowait skipifsilent
; Started by Baddel's own update (/RELAUNCH): open the new version when done.
Filename: "{app}\Baddel.exe"; Parameters: "--after-update"; Check: Relaunch; Flags: nowait

[UninstallRun]
Filename: "{app}\Baddel.exe"; Parameters: "--start-at-sign-in off-if-this-copy"; Flags: runhidden waituntilterminated; RunOnceId: "BaddelStartAtSignInOff"

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
var
  WasOn: Boolean;
  Preselected: Boolean;
  Succeeded: Boolean;

{ Baddel's in-app update runs the installer with /RELAUNCH. }
function Relaunch(): Boolean;
begin
  Result := Pos('/RELAUNCH', Uppercase(GetCmdTail)) > 0;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssDone then
    Succeeded := True;
end;

{ An update that did not complete has put the previous files back; start that version
  again, so an in-app update never leaves the user without Baddel. }
procedure DeinitializeSetup();
var
  Code: Integer;
  Program: String;
begin
  if Relaunch() and not Succeeded then
  begin
    try
      Program := ExpandConstant('{app}\Baddel.exe');
    except
      Program := '';
    end;
    if (Program <> '') and FileExists(Program) then
      Exec(Program, '', '', SW_SHOWNORMAL, ewNoWait, Code);
  end;
end;

function InitializeSetup(): Boolean;
begin
  { Whether Baddel already starts at sign-in, for this or another copy. }
  WasOn := RegValueExists(HKEY_CURRENT_USER, RunKey, 'Baddel');
  Result := True;
end;

function ExplicitTasks(): Boolean;
var
  Tail: String;
begin
  Tail := Uppercase(GetCmdTail);
  Result := (Pos('/TASKS=', Tail) > 0) or (Pos('/MERGETASKS=', Tail) > 0);
end;

{ In the wizard the option starts ticked when Baddel already starts at sign-in, so
  upgrading never turns it off unless the user unticks it. }
procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpSelectTasks) and not Preselected then
  begin
    Preselected := True;
    if WasOn and not ExplicitTasks() then
      WizardSelectTasks('startatsignin');
  end;
end;

{ A silent install keeps the current state unless /TASKS or /MERGETASKS says otherwise. }
function StartAtSignInWanted(): Boolean;
begin
  if WizardSilent() and not ExplicitTasks() then
    Result := WasOn
  else
    Result := WizardIsTaskSelected('startatsignin');
end;
