; Installer for Master Control Dock. Built on the server, not on a developer
; machine - see .github/workflows/release.yml.
;
; Per user, never per machine: the program needs nothing from administrator
; rights (the one thing that does, the sensor service, is put in by its own
; button with its own prompt), and asking for them here would put a consent
; dialog in front of a strip of numbers.

#define AppName "Master Control Dock"
#define AppExe "MasterControlDock.exe"
#define ServiceExe "MasterControlDock.Sensors.exe"
#define AppPublisher "electronic-mars"
#define AppUrl "https://github.com/electronic-mars/MCD"
#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\build\app"
#endif
#ifndef ServiceDir
  #define ServiceDir "..\build\service"
#endif

[Setup]
; Never change this: it is how Windows recognises an upgrade of the same program.
AppId={{B3D5A6E1-4C27-4F9A-8E52-6A1C0D7F93B8}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}/issues
AppUpdatesURL={#AppUrl}/releases
DefaultDirName={autopf}\MasterControlDock
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
; Per user unless the person asks for more: the first page offers "for all
; users" and, only then, asks for administrator rights. {autopf} is the user's
; own Programs folder in the first case and Program Files in the second, so a
; folder under Program Files no longer fails with "access denied".
PrivilegesRequiredOverridesAllowed=dialog
OutputBaseFilename=MasterControlDock-{#AppVersion}-setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\{#AppExe}
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
; Not CloseApplications: that ends the process, and a bar that is ended instead
; of asked to stop leaves its strip of the desktop reserved until the next
; sign-out. The program has a proper way to be told to stop - started with
; --exit it signals the running copy - and PrepareToInstall below uses it.
CloseApplications=no
RestartApplications=no
SetupMutex=MasterControlDockSetup
ShowLanguageDialog=auto

; Shown in the language of Windows when there is one of ours, and in a list to
; pick from when there is not. The program itself starts in the language of
; Windows as well.
[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "uk"; MessagesFile: "compiler:Languages\Ukrainian.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"
Name: "it"; MessagesFile: "compiler:Languages\Italian.isl"
Name: "pt"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"
Name: "pl"; MessagesFile: "compiler:Languages\Polish.isl"
Name: "cs"; MessagesFile: "compiler:Languages\Czech.isl"
Name: "nl"; MessagesFile: "compiler:Languages\Dutch.isl"
Name: "tr"; MessagesFile: "compiler:Languages\Turkish.isl"
Name: "ja"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "ko"; MessagesFile: "compiler:Languages\Korean.isl"
; Not shipped with the compiler; the file is Inno Setup's own, kept beside this script.
Name: "zh"; MessagesFile: "languages\ChineseSimplified.isl"

[CustomMessages]
en.Autostart=Start with Windows
en.KeepSettings=Keep my settings
ru.Autostart=Запускать при входе в Windows
ru.KeepSettings=Сохранить мои настройки
uk.Autostart=Запускати з Windows
uk.KeepSettings=Зберегти мої налаштування
de.Autostart=Mit Windows starten
de.KeepSettings=Meine Einstellungen behalten
es.Autostart=Iniciar con Windows
es.KeepSettings=Conservar mi configuración
fr.Autostart=Démarrer avec Windows
fr.KeepSettings=Conserver mes paramètres
it.Autostart=Avvia con Windows
it.KeepSettings=Mantieni le mie impostazioni
pt.Autostart=Iniciar com o Windows
pt.KeepSettings=Manter minhas configurações
pl.Autostart=Uruchamiaj z systemem Windows
pl.KeepSettings=Zachowaj moje ustawienia
cs.Autostart=Spustit s Windows
cs.KeepSettings=Zachovat moje nastavení
nl.Autostart=Starten met Windows
nl.KeepSettings=Mijn instellingen behouden
tr.Autostart=Windows ile başlat
tr.KeepSettings=Ayarlarımı koru
ja.Autostart=Windowsとともに起動
ja.KeepSettings=設定を保持する
ko.Autostart=Windows 시작 시 실행
ko.KeepSettings=내 설정 유지
zh.Autostart=随 Windows 启动
zh.KeepSettings=保留我的设置

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked
Name: "autostart"; Description: "{cm:Autostart}"

; What earlier versions installed and this one does not. Setup only ever adds
; and replaces, so a file that a version stops bringing stays for good. This
; runs before anything is copied: a name here that is still needed comes back.
; When a package is dropped or a file renamed, its name goes here.
[InstallDelete]
; .NET's debugging library, named after its exact build: one more is left
; behind by every update of .NET.
Type: files; Name: "{app}\mscordaccore_amd64_amd64_*.dll"
; The parts of the Windows App SDK nobody calls, dropped in 0.1.14.
Type: files; Name: "{app}\DirectML.dll"
Type: files; Name: "{app}\onnxruntime.dll"
Type: files; Name: "{app}\Microsoft.ML.OnnxRuntime.dll"
Type: files; Name: "{app}\Microsoft.Graphics.Imaging*"
Type: files; Name: "{app}\Microsoft.Graphics.Internal.Imaging.winmd"
Type: files; Name: "{app}\Microsoft.Windows.AI.*"
Type: files; Name: "{app}\Microsoft.Windows.ImageCreationInternal.winmd"
Type: files; Name: "{app}\Microsoft.Windows.Internal.*.winmd"
Type: files; Name: "{app}\Microsoft.Windows.Private*.winmd"
Type: files; Name: "{app}\Microsoft.Windows.Search.*"
Type: files; Name: "{app}\Microsoft.Windows.SemanticSearch*.winmd"
Type: files; Name: "{app}\Microsoft.Windows.Vision*.winmd"
Type: files; Name: "{app}\Microsoft.Windows.Widgets.*"
Type: files; Name: "{app}\Microsoft.Windows.Workloads.*"
Type: files; Name: "{app}\NPUDetect.dll"
Type: files; Name: "{app}\PerceptiveStreaming.dll"
Type: files; Name: "{app}\SessionHandleIPCProxyStub.dll"
Type: files; Name: "{app}\System.Numerics.Tensors.dll"
Type: files; Name: "{app}\workloads*.json"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; The sensor service ships here only to be installed from: run with --install,
; which takes rights, it copies itself into a folder under Program Files that
; only administrators can change, and Windows runs it from there as the
; system. So this file is never the one in use.
Source: "{#ServiceDir}\{#ServiceExe}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; The same value the program writes itself, so the two never disagree.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; \
    ValueType: string; ValueName: "MasterControlDock"; \
    ValueData: """{app}\{#AppExe}"""; \
    Flags: uninsdeletevalue; Tasks: autostart
; Removed on uninstall even if it was switched on from inside the program later.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; \
    ValueType: none; ValueName: "MasterControlDock"; Flags: uninsdeletevalue
; The name and icon its notifications carry, which the program registers when
; it starts.
Root: HKCU; Subkey: "Software\Classes\AppUserModelId\ElectronicMars.MasterControlDock"; \
    Flags: uninsdeletekey dontcreatekey

[Run]
; A sensor service that is already on the machine is brought up to date with
; the program. Before, it stayed the version it was first installed as: its
; files are in use for as long as Windows runs. An install for one person has
; no rights to do this; there the program offers it, on its Sensors page.
Filename: "{app}\{#ServiceExe}"; Parameters: "--install"; Flags: runhidden; Check: ServiceToUpdate
; runasoriginaluser: an install "for all users" runs Setup elevated, and a program
; started from it would inherit that. An elevated WinUI program cannot take part in
; drag and drop, so nothing could be dragged onto the bar.
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; \
    Flags: nowait postinstall skipifsilent runasoriginaluser
; The program updating itself runs this installer silently and then stops, so its
; own files can be replaced. Silent skips the tick box above, so without this
; line the update would end with the program simply gone. The flag is ours and
; is passed only on that path.
Filename: "{app}\{#AppExe}"; Flags: nowait runasoriginaluser; Check: WasStartedByTheProgram

[UninstallRun]
; Only an uninstall for all users has the rights to take the service out; one
; for a single person cannot, and leaves it where it is harmless - under
; Program Files, where only administrators can change it.
Filename: "{app}\{#ServiceExe}"; Parameters: "--uninstall"; Flags: runhidden skipifdoesntexist; RunOnceId: "RemoveSensorService"; Check: IsAdminInstallMode

[Code]
{ The file the sensor service is registered to run from; empty when there is
  no such service. }
function ServiceFile: String;
begin
  Result := '';
  RegQueryStringValue(HKLM, 'SYSTEM\CurrentControlSet\Services\MasterControlDockSensors', 'ImagePath', Result);
  Result := RemoveQuotes(Result);
end;

function ServiceToUpdate: Boolean;
begin
  Result := IsAdminInstallMode and (ServiceFile <> '');
end;

function WasStartedByTheProgram: Boolean;
begin
  Result := ExpandConstant('{param:RELAUNCH|0}') = '1';
end;

{ Asks a running copy to stop, the way the program itself understands, and
  waits until it has: its single-instance mutex goes when it is done giving
  the desktop back. A fixed four seconds was not always enough, and a copy
  still holding its files made a silent update give up halfway - after the
  program had already left, so there were no bars at all. }
procedure StopRunningCopy;
var
  Exe: String;
  Code: Integer;
  Waited: Integer;
begin
  Exe := ExpandConstant('{app}\{#AppExe}');
  if FileExists(Exe) then
  begin
    Exec(Exe, '--exit', '', SW_HIDE, ewWaitUntilTerminated, Code);
    Waited := 0;
    while CheckForMutexes('Local\MasterControlDockSingleInstance') and (Waited < 30000) do
    begin
      Sleep(250);
      Waited := Waited + 250;
    end;
    { The process itself ends a moment after it lets the mutex go. }
    Sleep(1000);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningCopy;
  Result := '';
end;

{ Up to 0.1.25 the service came as a folder of 230 files, and the oldest
  versions ran it from there. The folder goes unless one still does. }
procedure CurStepChanged(CurStep: TSetupStep);
var
  Old: String;
begin
  Old := ExpandConstant('{app}\SensorHost');
  if (CurStep = ssPostInstall) and (Pos(Lowercase(Old) + '\', Lowercase(ServiceFile)) = 0) then
    DelTree(Old, True, True, True);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Data: String;
  Code: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    StopRunningCopy;
    { A processor profile changes the Windows power plan, and the change
      outlives the program: the program puts the plan back while its files
      are still here to do it. }
    if FileExists(ExpandConstant('{app}\{#AppExe}')) then
      Exec(ExpandConstant('{app}\{#AppExe}'), '--restore-plan', '', SW_HIDE, ewWaitUntilTerminated, Code);
  end;

  { Settings live outside the program folder so that an update does not lose
    them; that also means an uninstall leaves them behind unless we ask. }
  if CurUninstallStep = usPostUninstall then
  begin
    Data := ExpandConstant('{localappdata}\MCD');
    if DirExists(Data) then
      if SuppressibleMsgBox(ExpandConstant('{cm:KeepSettings}') + #13#10 + Data,
                            mbConfirmation, MB_YESNO, IDYES) = IDNO then
        DelTree(Data, True, True, True);
  end;
end;
