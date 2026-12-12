; Per-user installer for Stash (clipboard history + screenshots). Build with installer\build.ps1.
; No admin rights: installs to %LOCALAPPDATA%\Programs\StashClipboard like the main install.
; The app registers its own StashClipboard logon task on first launch, so setup only launches it once.

#define AppExe "StashClipboard.exe"
#define AppVersion GetVersionNumbersString(AddBackslash(SourcePath) + "publish\" + AppExe)

[Setup]
AppId={{79A9A32A-D881-43BA-B09B-2B047092507F}
AppName=Stash
AppVersion={#AppVersion}
AppVerName=Stash {#AppVersion}
VersionInfoVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\StashClipboard
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Windows 10 2004+: older builds black out the recording frame instead of hiding it (WDA_EXCLUDEFROMCAPTURE).
MinVersion=10.0.19041
OutputDir=Output
OutputBaseFilename=StashSetup
SetupIconFile=..\Stash\Assets\Stash.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName=Stash
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
; Setup stops the running app itself (see PrepareToInstall), so Restart Manager is not needed.
CloseApplications=no
RestartApplications=no

[Messages]
FinishedLabel=Stash is now running (its icon is in the taskbar tray) and will start by itself every time you sign in.%n%nWin+V  -  clipboard history%nWin+Shift+S  -  screenshot, GIF or video
FinishedLabelNoIcons=Stash is now running (its icon is in the taskbar tray) and will start by itself every time you sign in.%n%nWin+V  -  clipboard history%nWin+Shift+S  -  screenshot, GIF or video

[Files]
Source: "publish\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
; Same name and target the app itself maintains, so it never adds a second shortcut.
Name: "{userprograms}\Stash"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Comment: "Stash clipboard history (Win+V) and screen capture (Win+Shift+S)"

[Run]
; Not optional: this first launch creates the StashClipboard logon task and starts Stash through it.
Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; StatusMsg: "Starting Stash..."; Flags: nowait

[UninstallDelete]
Type: files; Name: "{userprograms}\Stash.lnk"
Type: filesandordirs; Name: "{app}"

[Code]
procedure StopStash();
var
  Code: Integer;
begin
  Exec(ExpandConstant('{sys}\schtasks.exe'), '/End /TN StashClipboard', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AppExe}', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Sleep(1000);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  // Updating over a running copy: stop it so its files can be replaced.
  StopStash();
  Result := '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Code: Integer;
  Data: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    StopStash();
    Exec(ExpandConstant('{sys}\schtasks.exe'), '/Delete /TN StashClipboard /F', '', SW_HIDE, ewWaitUntilTerminated, Code);
  end;
  if CurUninstallStep = usPostUninstall then
  begin
    Data := ExpandConstant('{localappdata}\Stash');
    if DirExists(Data) then
      if SuppressibleMsgBox('Also delete the saved clipboard history and settings?' + #13#10#13#10 +
         'Screenshots and recordings in Pictures\Stash are kept either way.',
         mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
        DelTree(Data, True, True, True);
  end;
end;
