; Build with Build-Installer.ps1. The application data is outside {app}.
#define Product "Cinplex Server"
#define ServerExe "Cinplex.Server.exe"
#ifdef TestRoot
  #define Home TestRoot + "\program"
  #define Menu TestRoot + "\menu"
  #define Startup TestRoot + "\startup"
#else
  #define Home "{localappdata}\Programs\Cinplex Server"
  #define Menu "{userprograms}"
  #define Startup "{userstartup}"
#endif

[Setup]
AppId=Cinplex.Server
AppName={#Product}
AppVersion={#ReleaseVersion}
AppPublisher=Cinplex
VersionInfoVersion={#ReleaseVersion}.0
VersionInfoDescription=Установка Cinplex Server
DefaultDirName={#Home}
DisableDirPage=yes
DisableProgramGroupPage=yes
UsePreviousAppDir=no
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
WizardStyle=modern
SetupIconFile=Cinplex.Server\Cinplex.ico
UninstallDisplayIcon={app}\{#ServerExe}
OutputBaseFilename=Cinplex-Server-{#ReleaseVersion}-win-x64
Compression=lzma2/fast
SolidCompression=yes
CloseApplications=no
RestartApplications=no
#ifdef TestRoot
CreateUninstallRegKey=no
SetupMutex=Local\Cinplex.TestSetup
#else
AppMutex=Local\Cinplex.Server
SetupMutex=Local\Cinplex.Server.Setup
#endif

[Languages]
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"

[Messages]
SetupAppRunningError=Закройте Cinplex Server через значок в трее Windows, выбрав «Выход». Затем нажмите «ОК», чтобы продолжить установку.
UninstallAppRunningError=Закройте Cinplex Server через значок в трее Windows, выбрав «Выход». Затем нажмите «ОК», чтобы продолжить удаление.

[Files]
Source: "{#Payload}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{#Menu}\{#Product}"; Filename: "{app}\{#ServerExe}"; WorkingDir: "{app}"
Name: "{#Startup}\{#Product}"; Filename: "{app}\{#ServerExe}"; Parameters: "--startup"; WorkingDir: "{app}"

#ifndef TestRoot
[Run]
Filename: "{app}\{#ServerExe}"; Parameters: "--open-panel"; WorkingDir: "{app}"; Flags: nowait
#endif

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Existing: Int64;
begin
  Result := '';
  if CompareText(ExpandConstant('{app}'), ExpandConstant('{#Home}')) <> 0 then
    Result := 'Установите Cinplex Server в стандартную папку текущего пользователя.'
  else if GetPackedVersion(ExpandConstant('{app}\{#ServerExe}'), Existing) and
    (ComparePackedVersion(Existing, PackVersionComponents({#StringChange(ReleaseVersion, ".", ",")},0)) > 0) then
    Result := 'Уже установлена более новая версия Cinplex Server.';
end;
