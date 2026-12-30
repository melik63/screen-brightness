; Per-user installer, no administrator rights. Built by build.ps1.
#ifndef AppVersion
  #error AppVersion is not set, use build.ps1
#endif

[Setup]
AppId={{6F0C1B52-3D0E-4B7C-9A55-0D6B7F2E41C8}
AppName=BrightnessKeys
AppVersion={#AppVersion}
AppPublisher=melik63
AppPublisherURL=https://github.com/melik63/screen-brightness
DefaultDirName={localappdata}\Programs\BrightnessKeys
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
MinVersion=10.0
OutputDir=..\dist
OutputBaseFilename=BrightnessKeys-Setup-{#AppVersion}
SetupIconFile=..\src\BrightnessKeys.ico
UninstallDisplayIcon={app}\BrightnessKeys.exe
VersionInfoVersion={#AppVersion}
WizardStyle=modern
; A running copy is closed in [Code] so that it restores 100% brightness.
CloseApplications=no

[Languages]
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
ru.Autostart=Запускать автоматически при входе в Windows
en.Autostart=Start automatically when I sign in to Windows
ru.StillRunning=Не удалось закрыть BrightnessKeys. Завершите программу через значок в трее и повторите.
en.StillRunning=Could not close BrightnessKeys. Exit it from the tray icon and try again.

[Tasks]
Name: "autostart"; Description: "{cm:Autostart}"

[Files]
Source: "..\build\BrightnessKeys.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\BrightnessKeys"; Filename: "{app}\BrightnessKeys.exe"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "BrightnessKeys"; ValueData: """{app}\BrightnessKeys.exe"""; Flags: uninsdeletevalue; Tasks: autostart
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "BrightnessKeys"; Flags: deletevalue; Tasks: not autostart
Root: HKCU; Subkey: "Software\BrightnessKeys"; ValueType: none; Flags: uninsdeletekey

[Run]
Filename: "{app}\BrightnessKeys.exe"; Description: "{cm:LaunchProgram,BrightnessKeys}"; Flags: nowait postinstall

[UninstallDelete]
Type: files; Name: "{app}\BrightnessKeys.log"

[Code]
const
  WM_CLOSE = $0010;

{ Closes a running copy the same way as its tray menu does and waits for it to exit. }
function CloseRunning(): Boolean;
var
  Wnd: HWND;
  I: Integer;
begin
  Wnd := FindWindowByWindowName('BrightnessKeysWindow');
  if Wnd <> 0 then
    PostMessage(Wnd, WM_CLOSE, 0, 0);
  for I := 1 to 50 do
  begin
    if not CheckForMutexes('Local\BrightnessKeys') then
      Break;
    Sleep(200);
  end;
  Result := not CheckForMutexes('Local\BrightnessKeys');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not CloseRunning() then
    Result := CustomMessage('StillRunning');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep = usUninstall) and not CloseRunning() then
  begin
    SuppressibleMsgBox(CustomMessage('StillRunning'), mbError, MB_OK, IDOK);
    Abort;
  end;
end;
