[Setup]
AppId={{AA0B1B4F-BD37-4399-BF43-50D82FC6D4B9}
AppName=LECTOR
AppVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\LECTOR
DefaultGroupName=LECTOR
PrivilegesRequired=lowest
MinVersion=10.0.19041
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern
SetupIconFile=..\src\LECTOR.App\Assets\LECTOR.ico
UninstallDisplayIcon={app}\LECTOR.exe
OutputDir={#OutputDir}
OutputBaseFilename=LECTOR-Windows-x64-Setup

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\LECTOR"; Filename: "{app}\LECTOR.exe"
Name: "{autodesktop}\LECTOR"; Filename: "{app}\LECTOR.exe"; Tasks: desktopicon
