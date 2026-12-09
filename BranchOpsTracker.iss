; Branch Ops Tracker - Inno Setup Installer Script (packages the native BranchOpsTracker.exe launcher + index.html)
; Requires Inno Setup 6.3 or newer.  Run Build-All-Portable-And-Setup.bat (it builds the .exe first, then this installer).
#if VER < EncodeVer(6,3,0)
  #error Inno Setup 6.3 or newer is required. Download it from https://jrsoftware.org/isdl.php
#endif
#define MyAppName "Branch Ops Tracker"
#define MyAppVersion "1.23.13"
#define MyAppPublisher "Branch Ops Suite"
#define MyAppExeName "BranchOpsTracker.exe"
#define PortableExe "Output\BranchOpsTracker_Portable\BranchOpsTracker.exe"
#if !FileExists(SourcePath + "\" + PortableExe)
  #error BranchOpsTracker.exe is missing. Run Build-All-Portable-And-Setup.bat (not this .iss directly) so the launcher is compiled first.
#endif
#if !FileExists(SourcePath + "\BranchOpsTracker.ico")
  #error BranchOpsTracker.ico is missing next to this script.
#endif
#if !FileExists(SourcePath + "\index.html")
  #error index.html is missing next to this script.
#endif

[Setup]
; Never change AppId: it is how upgrades replace the old version instead of installing side by side
AppId={{A7F4C8B2-9E1D-43B5-8C2A-55D9E1F0B4A1}}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} v{#MyAppVersion}
VersionInfoVersion={#MyAppVersion}.0
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
AllowNoIcons=yes
OutputDir=Output
OutputBaseFilename=BranchOpsTracker_v{#MyAppVersion}_Setup
SetupIconFile=BranchOpsTracker.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/ultra
SolidCompression=yes
WizardStyle=modern
ArchitecturesInstallIn64BitMode=x64compatible
; install for all users when run as admin, or just for the current user without admin rights
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
; do not start two installers at once
SetupMutex=BranchOpsTrackerSetupMutex
; the app is a browser window + a small background helper (BranchOpsTracker.exe); the helper is stopped in [Code] below
CloseApplications=no
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PortableExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "index.html"; DestDir: "{app}"; Flags: ignoreversion
Source: "BranchOpsTracker.ico"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\BranchOpsTracker.ico"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\BranchOpsTracker.ico"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
{ BranchOpsTracker.exe keeps a tiny local helper running while the app window is open (it is what opens File Explorer).
  Stop it before files are replaced / removed so upgrades and uninstalls never hit "file in use". }
procedure StopHelper();
var ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM BranchOpsTracker.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopHelper();
  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  StopHelper();
  Result := True;
end;

{ Your data lives in %LocalAppData%\BranchOpsTracker (outside the install folder), so upgrades and re-installs keep it.
  On uninstall it is KEPT unless you explicitly say yes. Silent uninstalls always keep it. }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    if MsgBox('Also delete the saved Branch Ops data on this computer?' + #13#10#13#10 +
              'Choose No to keep your data for a future install.',
              mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      DelTree(ExpandConstant('{localappdata}\BranchOpsTracker'), True, True, True);
  end;
end;
