; FopherSync Inno Setup Script
; Classic, user-friendly installation wizard with EULA, license agreement, and customizable options.

#define MyAppName "FopherSync"
#define MyAppVersion "1.9.0"
#define MyAppPublisher "Fopher"
#define MyAppURL "https://github.com/fopher/fophersync"
#define MyAppExeName "FopherSync.exe"

[Setup]
; Unique application GUID
AppId={{9F82B931-41F5-40CE-A69D-3EB419409841}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}

; 64-bit application architecture
ArchitecturesInstallIn64BitMode=x64compatible

; Installation target directory defaults to Program Files (C:\Program Files\FopherSync)
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}

; Classic old-school wizard presentation
WizardStyle=classic
DisableWelcomePage=no
DisableDirPage=no
DisableProgramGroupPage=no
DisableReadyPage=no
DisableFinishedPage=no

; Clean shutdown and process termination
CloseApplications=force
CloseApplicationsFilter=*{#MyAppExeName}*

; License agreement presentation (requires user acceptance before proceeding)
LicenseFile=..\packaging\agreement.txt

; Output setup executable
OutputDir=..\dist
OutputBaseFilename=FopherSync_Setup_v{#MyAppVersion}
Compression=lzma2/ultra64
SolidCompression=yes

; Require administrator privileges to install into Program Files
PrivilegesRequired=admin

; Visual assets & icons
SetupIconFile=..\src\FopherSync.Wpf\Assets\app.ico
UninstallDisplayIcon={app}\Assets\app.ico
ChangesAssociations=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "startupicon"; Description: "Start FopherSync automatically when Windows starts"; GroupDescription: "Startup Options:"

[Files]
; Main application binaries and assets
Source: "..\src\FopherSync.Wpf\bin\Release\net8.0-windows\win-x64\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

; EULA and License agreement files placed directly in the installation folder
Source: "..\packaging\eula.txt"; DestDir: "{app}"; DestName: "EULA.txt"; Flags: ignoreversion
Source: "..\packaging\license.txt"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion
Source: "..\packaging\agreement.txt"; DestDir: "{app}"; DestName: "Agreement.txt"; Flags: ignoreversion

; Standalone Uninstaller scripts placed directly into the application folder
Source: "..\packaging\Uninstall-FopherSync.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\packaging\Uninstall.bat"; DestDir: "{app}"; Flags: ignoreversion

; Application icon
Source: "..\src\FopherSync.Wpf\Assets\app.ico"; DestDir: "{app}\Assets"; Flags: ignoreversion

[Icons]
; Start Menu shortcuts
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\app.ico"; Comment: "FopherSync Backup Orchestrator"
Name: "{group}\View EULA & License"; Filename: "{sys}\notepad.exe"; Parameters: """{app}\Agreement.txt"""; IconFilename: "{app}\Assets\app.ico"; Comment: "View End User License Agreement & License"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"; IconFilename: "{app}\Assets\app.ico"; Comment: "Uninstall FopherSync"

; Desktop shortcut
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\app.ico"; Comment: "{#MyAppName}"; Tasks: desktopicon

; Windows startup shortcut
Name: "{userstartup}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\app.ico"; Comment: "{#MyAppName}"; Tasks: startupicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Force-terminate any running FopherSync process INCLUDING its child tree (/T):
; without /T a live robocopy backup child survives the kill and keeps writing
; while files are deleted (M8, finding M7a). Job-level refusal happens earlier
; (InitializeUninstall), so this kill only ever sees an idle app.
Filename: "taskkill.exe"; Parameters: "/F /T /IM {#MyAppExeName}"; Flags: runhidden; RunOnceId: "KillApp"
; Delete all FopherSync scheduled tasks from Windows Task Scheduler
Filename: "schtasks.exe"; Parameters: "/Delete /TN ""FopherSync"" /F"; Flags: runhidden; RunOnceId: "DelTask1"
Filename: "schtasks.exe"; Parameters: "/Delete /TN ""FopherSync Backup"" /F"; Flags: runhidden; RunOnceId: "DelTask2"
Filename: "schtasks.exe"; Parameters: "/Delete /TN ""RoboCopyPlus"" /F"; Flags: runhidden; RunOnceId: "DelTask3"
Filename: "schtasks.exe"; Parameters: "/Delete /TN ""RoboCopyPlus Backup"" /F"; Flags: runhidden; RunOnceId: "DelTask4"

[UninstallDelete]
; Delete all runtime generated files, logs, and assets in the installation folder
Type: filesandordirs; Name: "{app}"
; Clean up any shortcuts that might exist across user profiles
Type: files; Name: "{userstartup}\{#MyAppName}.lnk"
Type: files; Name: "{commonstartup}\{#MyAppName}.lnk"
Type: files; Name: "{autodesktop}\{#MyAppName}.lnk"
Type: files; Name: "{userdesktop}\{#MyAppName}.lnk"
Type: files; Name: "{commondesktop}\{#MyAppName}.lnk"
Type: files; Name: "{userdesktop}\Automatic Backup Sentry.lnk"
Type: files; Name: "{commondesktop}\Automatic Backup Sentry.lnk"
Type: filesandordirs; Name: "{userprograms}\{#MyAppName}"
Type: filesandordirs; Name: "{commonprograms}\{#MyAppName}"

[Code]
// Refresh Windows Explorer icon cache
procedure SHChangeNotify(wEventId: Integer; uFlags: Cardinal; dwItem1, dwItem2: Integer);
  external 'SHChangeNotify@shell32.dll stdcall';

// M8 (finding M7a): backup-job detection shared by the install and uninstall
// guards. The child PowerShell probe exits 1 when a backup is active, 0 when
// clear. It checks (1) any running robocopy.exe - machine-wide, so it also
// catches orphans left by pre-M8 kills - and (2) any H5 job sidecar in
// %LOCALAPPDATA%\FopherSync\locks whose recorded PID is still alive (a stale
// sidecar from a killed process does not block, unless its PID was recycled).
// Fail-open: if the probe
// itself cannot run, the guards proceed (PowerShell is present on every
// supported Windows version). Note: under an elevated install by a DIFFERENT
// Windows account the per-user sidecars are not visible; the machine-wide
// robocopy check still covers a running backup.
// Known residual (booked, @skeptic M8): a job that starts in the seconds
// between PrepareToInstall and the Inno-internal CloseApplications force-kill
// is not covered (that kill has no /T and no script hook). Harm is bounded -
// the orphan writes to the backup destination, not {app} - and self-detecting:
// the stale sidecar plus a live robocopy is caught by the NEXT guard run.
function BackupJobRunning: Boolean;
var
  ResultCode: Integer;
  PsCommand: String;
begin
  ResultCode := 0;
  PsCommand := '-NoProfile -NonInteractive -Command "$busy = [bool](Get-Process robocopy -ErrorAction SilentlyContinue); if (-not $busy) { $lockDir = Join-Path $env:LOCALAPPDATA ''FopherSync\locks''; if (Test-Path $lockDir) { foreach ($f in Get-ChildItem $lockDir -Filter *.lock -ErrorAction SilentlyContinue) { try { $info = Get-Content $f.FullName -Raw | ConvertFrom-Json; if ($info.Pid -and (Get-Process -Id $info.Pid -ErrorAction SilentlyContinue)) { $busy = $true; break } } catch { } } } }; if ($busy) { exit 1 } else { exit 0 }"';
  if Exec('powershell.exe', PsCommand, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Result := (ResultCode = 1)
  else
    Result := False;
end;

// M8 (finding M7a): refuse uninstall while a backup job is running - killing
// a live robocopy mid-copy can leave a partial backup. Returning False here
// exits the uninstaller before any files, scheduled tasks, or shortcuts are
// touched.
function InitializeUninstall: Boolean;
begin
  if BackupJobRunning then
  begin
    MsgBox('A backup job is currently running on this computer. Uninstalling now would interrupt it and may leave a partial backup.' + #13#10#13#10 +
           'Wait for the backup to finish, then run the uninstaller again. If you started the backup in FopherSync, you can click Stop Backup instead.',
           mbConfirmation, MB_OK);
    Result := False;
  end
  else
    Result := True;
end;

// M8 (finding M7a): refuse install while a backup job is running. This runs
// BEFORE the CloseApplications check, so an idle FopherSync.exe is still
// force-closed automatically; only an active backup blocks the install.
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  NeedsRestart := False;
  if BackupJobRunning then
    Result := 'A backup job is currently running on this computer. Installing now would interrupt it and may leave a partial backup.' + #13#10#13#10 +
              'Wait for the backup to finish, then run the installer again. If you started the backup in FopherSync, you can click Stop Backup instead.'
  else
    Result := '';
end;

// M10 hardening (2026-12-23): a silent uninstall (/SILENT, /VERYSILENT - the
// registered QuietUninstallString and the Windows Settings "Uninstall" button)
// must never prompt and never delete user data. The purge prompt below is a
// Yes-default dialog; in a click-through silent flow it is a data-loss trap,
// and under /VERYSILENT its return value is not a real user choice. Consistent
// with L9 (GUI purge checkbox default unchecked; -PurgeUserData dropped from
// QuietUninstallString): the quiet path keeps data, purging is an explicit
// GUI choice (or the standalone PS1 uninstaller's -PurgeUserData flag).
// ParamCount/ParamStr see the forwarded non-internal uninstall parameters
// (Inno filters out automatic internal params like /SECONDPHASE= before the
// script runs); /SUPPRESSMSGBOXES is included because a suppressed prompt is
// also not a real user choice (safe direction: keep data).
// Syntax note: Pascal Script string = is case-sensitive, so each param is
// UpperCase-normalized; the body uses only core support functions (no
// Exit-with-value or Break reliance). Docs-verified 2026-12-23.
function IsSilentUninstall: Boolean;
var
  I: Integer;
  P: String;
begin
  Result := False;
  for I := 1 to ParamCount do
  begin
    P := UpperCase(ParamStr(I));
    if (P = '/SILENT') or (P = '/VERYSILENT') or (P = '/SUPPRESSMSGBOXES') then
      Result := True;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  AppDataDir, LegacyDir, AppDir: String;
  DelData: Integer;
  ResultCode: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    // Terminate any running FopherSync instance, INCLUDING its child tree
    // (/T - M8 finding M7a: a live robocopy child must never be orphaned by
    // the kill). Job-level refusal happens earlier in InitializeUninstall;
    // a job started during the confirmation dialog is not caught, but /T
    // bounds the harm (no orphans - at worst an early-stopped partial copy
    // of that fresh job). Booked residual, @skeptic M8.
    Exec('taskkill.exe', '/F /T /IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

    // Delete Windows Task Scheduler tasks
    Exec('schtasks.exe', '/Delete /TN "FopherSync" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Exec('schtasks.exe', '/Delete /TN "FopherSync Backup" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Exec('schtasks.exe', '/Delete /TN "RoboCopyPlus" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Exec('schtasks.exe', '/Delete /TN "RoboCopyPlus Backup" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

    // Prompt user to delete user configurations, history database, and logs.
    // GUI uninstalls only: silent uninstalls skip the prompt and keep all
    // user data (IsSilentUninstall above).
    if not IsSilentUninstall then
    begin
      DelData := MsgBox('Do you also want to remove all FopherSync backup job profiles, settings, history databases, and logs from this computer?' + #13#10#13#10 +
                        'Select "Yes" for a clean removal, or "No" to preserve your backup jobs for future installation.',
                        mbConfirmation, MB_YESNO);
      if DelData = IDYES then
      begin
        AppDataDir := ExpandConstant('{localappdata}\FopherSync');
        if DirExists(AppDataDir) then
          DelTree(AppDataDir, True, True, True);

        LegacyDir := ExpandConstant('{localappdata}\RoboCopyPlus');
        if DirExists(LegacyDir) then
          DelTree(LegacyDir, True, True, True);
      end;
    end;
  end;

  if CurUninstallStep = usPostUninstall then
  begin
    // Ensure the entire installation directory is completely removed
    AppDir := ExpandConstant('{app}');
    if DirExists(AppDir) then
      DelTree(AppDir, True, True, True);

    // Refresh Windows shell icon cache ($08000000 = SHCNE_ASSOCCHANGED)
    try
      SHChangeNotify($08000000, 0, 0, 0);
    except
    end;
  end;
end;
