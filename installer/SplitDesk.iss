; SplitDesk-Installer (Inno Setup 6) – wird von der GitHub-Action gebaut.
; Installation pro Benutzer (ohne Admin), damit sich SplitDesk selbst aktualisieren kann.

#ifndef MyVersion
  #define MyVersion "0.0.0"
#endif

[Setup]
AppId={{7A3C2B1E-5D4F-4E8A-9B6C-2F1D3E4A5B6C}
AppName=SplitDesk
AppVersion={#MyVersion}
AppVerName=SplitDesk {#MyVersion}
AppPublisher=Easywipe91
AppPublisherURL=https://github.com/Easywipe91/SplitDesk
AppSupportURL=https://github.com/Easywipe91/SplitDesk/issues
DefaultDirName={localappdata}\Programs\SplitDesk
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\out
OutputBaseFilename=SplitDesk-Setup
SetupIconFile=..\SplitDesk\Assets\SplitDesk.ico
UninstallDisplayIcon={app}\SplitDesk.exe
UninstallDisplayName=SplitDesk
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=no

[Languages]
Name: "de"; MessagesFile: "compiler:Languages\German.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
de.Autostart=Mit Windows starten (im Hintergrund)
en.Autostart=Start with Windows (in background)
de.DeleteSettings=Auch die Einstellungen von SplitDesk löschen?
en.DeleteSettings=Also delete the SplitDesk settings?
de.NeedRuntime=SplitDesk benötigt die .NET 8 Desktop Runtime (x64). Jetzt die Download-Seite öffnen?
en.NeedRuntime=SplitDesk needs the .NET 8 Desktop Runtime (x64). Open the download page now?

[Tasks]
Name: "autostart"; Description: "{cm:Autostart}"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "..\out\SplitDesk.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\SplitDesk"; Filename: "{app}\SplitDesk.exe"
Name: "{userdesktop}\SplitDesk"; Filename: "{app}\SplitDesk.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "SplitDesk"; \
  ValueData: """{app}\SplitDesk.exe"" --background"; Tasks: autostart; Flags: uninsdeletevalue

[Run]
Filename: "{app}\SplitDesk.exe"; Description: "{cm:LaunchProgram,SplitDesk}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\SplitDesk.exe"; Parameters: "--background"; Flags: nowait skipifnotsilent

[UninstallRun]
; beendet SplitDesk, stellt Windows-Taskleiste und Andocken wieder her, entfernt den Autostart
Filename: "{app}\SplitDesk.exe"; Parameters: "--uninstall"; Flags: waituntilterminated runhidden; RunOnceId: "SplitDeskCleanup"

[UninstallDelete]
; Reste der Auto-Updates (SplitDesk.exe.old, .new, .failed …)
Type: filesandordirs; Name: "{app}"

[Code]
function HasDesktopRuntime: Boolean;
var
  Names: TArrayOfString;
  I: Integer;
begin
  Result := False;
  if RegGetValueNames(HKLM64, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App', Names) then
    for I := 0 to GetArrayLength(Names) - 1 do
      if Copy(Names[I], 1, 2) = '8.' then Result := True;
  if not Result then
    Result := DirExists(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App'));
end;

function InitializeSetup: Boolean;
var
  Code: Integer;
begin
  Result := True;
  if not HasDesktopRuntime then
    if MsgBox(CustomMessage('NeedRuntime'), mbConfirmation, MB_YESNO) = IDYES then
      ShellExec('open', 'https://dotnet.microsoft.com/download/dotnet/8.0', '', '', SW_SHOWNORMAL, ewNoWait, Code);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
  Exe: String;
begin
  Result := '';
  // Läuft SplitDesk schon? Sauber beenden (Taskleiste/Andocken werden dabei zurückgesetzt)
  Exe := ExpandConstant('{app}\SplitDesk.exe');
  if FileExists(Exe) then
    Exec(Exe, '--quit', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep = usPostUninstall) and not UninstallSilent then
    if MsgBox(CustomMessage('DeleteSettings'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      DelTree(ExpandConstant('{userappdata}\SplitDesk'), True, True, True);
end;
