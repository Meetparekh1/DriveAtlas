#define AppName "Smart Disk HUB"
#define AppExe "SmartDiskHub.exe"
#define Assets "..\..\src\SmartDiskHub.Desktop\Assets"

[Setup]
AppId={{4D9EC15D-5A8A-4D2A-B2D3-E55CF87E54B3}
AppName={#AppName}
AppVersion={#AppVersion}
VersionInfoVersion={#AppVersion}
AppPublisher={#AppName}
DefaultDirName={localappdata}\Programs\{#AppName}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.14393
DisableWelcomePage=no
DisableDirPage=no
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\{#AppExe}
SetupIconFile={#Assets}\SmartDiskHub.ico
WizardSmallImageFile={#Assets}\SmartDiskHub.png
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
Compression=lzma2/max
SolidCompression=yes
OutputBaseFilename=SmartDiskHub-Setup-v{#AppVersion}-win-x64

[Files]
Source: "{#PayloadRoot}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"

[Run]
Filename: "{app}\{#AppExe}"; Description: "Launch {#AppName}"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent

[Code]
procedure InitializeWizard();
begin
  WizardForm.WelcomeLabel2.Caption :=
    'Smart Disk HUB catalogues your drives so you can search for files even after a drive is disconnected.' + #13#10#13#10 +
    'It also finds duplicate files, displays drive health, and copies files with optional verification.' + #13#10#13#10 +
    'Click Next to choose where to install the app.';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  StartupCommand: String;
  RunKey: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    RunKey := 'Software\Microsoft\Windows\CurrentVersion\Run';
    if RegQueryStringValue(HKCU, RunKey, 'SmartDiskHub', StartupCommand) then
      if CompareText(StartupCommand, '"' + ExpandConstant('{app}\{#AppExe}') + '" --startup') = 0 then
        RegDeleteValue(HKCU, RunKey, 'SmartDiskHub');
  end;
end;
