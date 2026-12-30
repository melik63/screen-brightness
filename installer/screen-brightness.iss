; Per-user installer, no administrator rights. Built by build.ps1.
#ifndef AppVersion
  #error AppVersion is not set, use build.ps1
#endif

[Setup]
AppId={{B1E7A4D3-52C6-4F0B-8E19-7A3C95D06F42}
AppName=Screen Brightness
AppVersion={#AppVersion}
AppPublisher=melik63
AppPublisherURL=https://github.com/melik63/screen-brightness
DefaultDirName={localappdata}\Programs\screen-brightness
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
MinVersion=10.0
OutputDir=..\dist
OutputBaseFilename=screen-brightness-setup-{#AppVersion}
SetupIconFile=..\src\screen-brightness.ico
UninstallDisplayIcon={app}\screen-brightness.exe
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
ru.StillRunning=Не удалось закрыть Screen Brightness. Завершите программу через значок в трее и повторите.
en.StillRunning=Could not close Screen Brightness. Exit it from the tray icon and try again.

[Tasks]
Name: "autostart"; Description: "{cm:Autostart}"

[Files]
Source: "..\build\screen-brightness.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\Screen Brightness"; Filename: "{app}\screen-brightness.exe"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "ScreenBrightness"; ValueData: """{app}\screen-brightness.exe"""; Flags: uninsdeletevalue; Tasks: autostart
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "ScreenBrightness"; Flags: deletevalue; Tasks: not autostart
Root: HKCU; Subkey: "Software\ScreenBrightness"; ValueType: none; Flags: uninsdeletekey

[Run]
Filename: "{app}\screen-brightness.exe"; Description: "{cm:LaunchProgram,Screen Brightness}"; Flags: nowait postinstall

[UninstallDelete]
Type: files; Name: "{app}\screen-brightness.log"

[Code]
const
  WM_CLOSE = $0010;

{ Closes a running copy the same way as its tray menu does and waits for it to exit. }
function CloseRunning(): Boolean;
var
  Wnd: HWND;
  I: Integer;
begin
  Wnd := FindWindowByWindowName('ScreenBrightnessWindow');
  if Wnd <> 0 then
    PostMessage(Wnd, WM_CLOSE, 0, 0);
  for I := 1 to 50 do
  begin
    if not CheckForMutexes('Local\ScreenBrightness') then
      Break;
    Sleep(200);
  end;
  Result := not CheckForMutexes('Local\ScreenBrightness');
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
