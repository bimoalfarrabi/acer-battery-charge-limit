; BattCtl.iss - Inno Setup script for the Acer Battery desktop app.
; Build with ISCC.exe /DMyAppVersion=<version> /DPublishDir=<publish output>,
; see build-installer.ps1 or .github/workflows/release.yml.

#define MyAppName "Acer Battery"
#define MyAppPublisher "bimoalfarrabi"
#define MyAppExeName "BattCtl.App.exe"

#ifndef MyAppVersion
  #define MyAppVersion "0.0.0"
#endif
#ifndef PublishDir
  #define PublishDir "publish"
#endif

[Setup]
AppId={{6A5B4C9E-1D72-4E8F-9B3A-7C21D0F5E8A4}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\BattCtl.App
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern dynamic
SetupIconFile=..\src\BattCtl.App\Assets\AppIcon.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
CloseApplications=no
RestartApplications=no
AppMutex=BattCtl.App.Running
OutputDir=output
OutputBaseFilename=BattCtl-Setup-{#MyAppVersion}
Compression=lzma2
SolidCompression=yes
DisableProgramGroupPage=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: recursesubdirs
Source: "..\battctl-worker.ps1"; DestDir: "{autopf}\battctl"
Source: "..\battctl.ps1"; DestDir: "{autopf}\battctl"
Source: "..\battctl.cmd"; DestDir: "{autopf}\battctl"
Source: "..\wsl\battctl"; DestDir: "{autopf}\battctl"
Source: "..\battctl-install.ps1"; DestDir: "{app}\install"
Source: "..\installer\provision.ps1"; DestDir: "{app}\install"
Source: "..\installer\unprovision.ps1"; DestDir: "{app}\install"
Source: "..\installer\calibration-guard.ps1"; DestDir: "{app}\install"
; Second copy for ExtractTemporaryFile in PrepareToInstall: dontcopy keeps it
; off the target system, since the {app}\install copy above is already installed.
Source: "..\installer\calibration-guard.ps1"; DestDir: "{tmp}"; Flags: dontcopy

[Dirs]
; The mailbox must be writable by the normal user (medium IL); {app} stays admin-only.
Name: "{commonappdata}\battctl\mailbox"; Permissions: users-modify
; History is written by SYSTEM (BattCtlHistory task); the app only reads it.
Name: "{commonappdata}\battctl\history"; Permissions: users-readexec

[Icons]
Name: "{autoprograms}\Acer Battery"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"

[InstallDelete]
; Clear stale files from the previous {app} contents only. Never point this at
; {autopf}\battctl or C:\ProgramData\battctl - they hold user state.
Type: filesandordirs; Name: "{app}"

[Run]
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\install\provision.ps1"""; Flags: runhidden
Filename: "{app}\{#MyAppExeName}"; Flags: nowait runasoriginaluser

[UninstallRun]
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\install\unprovision.ps1"" {code:UnprovisionArgs}"; Flags: runhidden; RunOnceId: "BattCtlUnprovision"

[Code]
// version.txt: written at install time from {#MyAppVersion} so the app and the
// worker can report their version without reading the assembly.
procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    SaveStringToFile(ExpandConstant('{app}\version.txt'), '{#MyAppVersion}' + #13#10, False);
    SaveStringToFile(ExpandConstant('{autopf}\battctl\version.txt'), '{#MyAppVersion}' + #13#10, False);
  end;
end;

// Data stays on disk by default; the uninstall prompt below decides whether to
// remove it, and the [UninstallRun] entry receives the matching switch.
var
  RemoveDataOnUninstall: Boolean;

function UnprovisionArgs(Param: string): string;
begin
  if RemoveDataOnUninstall then
    Result := '-RemoveData'
  else
    Result := '-KeepData';
end;

const
  CalibrationBlockedMsg =
    'A battery calibration cycle is running. Stop calibration in Acer Battery, ' +
    'or run "battctl calibration:off" from an elevated prompt, then try again.';

// Runs the read-only calibration guard and reports its exit code. False when
// the guard could not run at all: an unrunnable check is unknown state, which
// does not block.
function RunCalibrationGuard(const GuardPath: string; var ExitCode: Integer): Boolean;
begin
  Result := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -ExecutionPolicy Bypass -File "' + GuardPath + '"',
    '', SW_HIDE, ewWaitUntilTerminated, ExitCode);
end;

function PrepareToInstall(var NeedsRestart: Boolean): string;
var
  GuardExitCode: Integer;
begin
  Result := '';
  if CheckForMutexes('BattCtl.App.Running') then
  begin
    Result := 'Acer Battery is running. Quit it from the tray menu, then run the installer again.';
    Exit;
  end;

  // Extracted from this setup's embedded [Files] data, so the guard always
  // matches the version being installed. Exit 10 is a firmware-confirmed
  // calibration cycle; unknown or unreadable state lets setup continue.
  ExtractTemporaryFile('calibration-guard.ps1');
  if RunCalibrationGuard(ExpandConstant('{tmp}\calibration-guard.ps1'), GuardExitCode) then
  begin
    if GuardExitCode = 10 then
      Result := CalibrationBlockedMsg;
  end;
end;

function InitializeUninstall(): Boolean;
var
  GuardPath: string;
  GuardExitCode: Integer;
begin
  Result := True;

  // The uninstaller must never force-kill the tray app: a killed process leaves
  // a ghost tray icon and can leave the worker mailbox mid-write.
  if CheckForMutexes('BattCtl.App.Running') then
  begin
    MsgBox('Acer Battery is running. Quit it from the tray menu, then uninstall again.', mbError, MB_OK);
    Result := False;
    Exit;
  end;

  // ExtractTemporaryFile is install-time only (the uninstaller carries no
  // [Files] data), so this runs the copy installed to {app}\install; the files
  // are removed only after this function returns True. A missing guard file
  // (for example removed by hand) does not block.
  GuardPath := ExpandConstant('{app}\install\calibration-guard.ps1');
  if FileExists(GuardPath) then
  begin
    if RunCalibrationGuard(GuardPath, GuardExitCode) then
    begin
      if GuardExitCode = 10 then
      begin
        // SuppressibleMsgBox so an unattended (/SILENT or /VERYSILENT)
        // uninstall reports instead of hanging on a dialog.
        SuppressibleMsgBox(CalibrationBlockedMsg, mbError, MB_OK, IDOK);
        Result := False;
        Exit;
      end;
    end;
  end;

  RemoveDataOnUninstall := False;
  if UninstallSilent then
    Exit;
  if MsgBox('Also remove your settings, logs, and battery history?', mbConfirmation, MB_YESNO) = IDYES then
    RemoveDataOnUninstall := True;
end;
