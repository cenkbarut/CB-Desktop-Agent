; CB Desktop Agent v2.3.4 — Inno Setup 6 Installer Script
; Developed by Cenk Barut

#define MyAppName "CB Desktop Agent"
#ifndef MyAppVersion
  #define MyAppVersion "2.3.4"
#endif
#ifndef MyShortVersion
  #define MyShortVersion "2.3.4"
#endif
#define MyAppPublisher "Cenk Barut"
#define MyAppExeName "CBDesktopAgent.exe"

[Setup]
AppId={{8D62A1B4-4F7C-4A28-9E15-CB0100002026}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} v{#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppCopyright=Copyright (c) 2026 Cenk Barut
VersionInfoVersion={#MyAppVersion}.0
VersionInfoCompany=Cenk Barut
VersionInfoProductName=CB Desktop Agent
VersionInfoDescription=CB Desktop Agent Installer (Windows 10/11 x64)
DefaultDirName={autopf}\CB Desktop Agent
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir=..\dist\CB Desktop Agent v{#MyShortVersion}
OutputBaseFilename=CBDesktopAgent_Setup
SetupIconFile=..\src\CBDesktopAgent.App\Resources\AppIcon.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
DisableWelcomePage=no
InfoBeforeFile=..\dist\CB Desktop Agent v{#MyShortVersion}\KURULUM_VE_KULLANIM.txt

[Languages]
Name: "turkish"; MessagesFile: "compiler:Languages\Turkish.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl"
Name: "french"; MessagesFile: "compiler:Languages\French.isl"
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "italian"; MessagesFile: "compiler:Languages\Italian.isl"
Name: "portuguese"; MessagesFile: "compiler:Languages\Portuguese.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "startupicon"; Description: "Start CB Desktop Agent automatically with Windows / Windows ile otomatik baslat"; GroupDescription: "Startup / Baslangic"; Flags: unchecked

[Files]
Source: "..\dist\CB Desktop Agent v{#MyShortVersion}\App\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\dist\CB Desktop Agent v{#MyShortVersion}\*.txt"; DestDir: "{app}\docs"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "CBDesktopAgent"; ValueData: """{app}\{#MyAppExeName}"""; Flags: uninsdeletevalue; Tasks: startupicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
  Choice: Integer;
begin
  if (CurUninstallStep = usPostUninstall) and (not UninstallSilent) then
  begin
    DataDir := ExpandConstant('{localappdata}\CBDesktopAgent');
    if DirExists(DataDir) then
    begin
      Choice := SuppressibleMsgBox(
        'Kisisel verilerinizi, ayarlarinizi, sifreli API anahtarinizi ve hafiza dosyalarinizi silmek ister misiniz?' + #13#10 +
        'Do you also want to delete your personal settings, encrypted API key, and local memory files?' + #13#10#13#10 +
        'Yes / Evet = Delete personal data' + #13#10 +
        'No / Hayir = Keep personal data',
        mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO);
      if Choice = IDYES then
      begin
        DelTree(DataDir, True, True, True);
      end;
    end;
  end;
end;
