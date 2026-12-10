; BClick Universal Windows Installer (Auto-detects 64-bit vs 32-bit Windows 10 & 11)
; Built with Inno Setup 6

#define MyAppName "BClick"
#define MyAppVersion "2.4.0"
#define MyAppPublisher "Bomboo Galway"
#define MyAppURL "https://bomboogalway.com"
#define MyAppExeName "BClick.exe"

[Setup]
AppId={{B1C14E20-8F5A-4B9E-A3D1-9C2F7BClick240}}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableDirPage=no
DisableProgramGroupPage=yes
LicenseFile=LICENSE.txt
OutputDir=..\publish\installer
OutputBaseFilename=BClick-Setup-v{#MyAppVersion}
SetupIconFile=..\src\BClick.App\Assets\Images\bclick.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName} ({#MyAppVersion})
Compression=lzma2/fast
SolidCompression=no
WizardStyle=modern
PrivilegesRequired=admin
MinVersion=10.0.17763
; Runs as 32-bit installer so it works on both 32-bit and 64-bit Windows,
; and installs in 64-bit mode automatically on 64-bit Windows!
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &Desktop shortcut"; GroupDescription: "Shortcuts:"
Name: "firewall"; Description: "Allow BClick through Windows Firewall on Private LAN networks (Recommended)"; GroupDescription: "Network & System:"
Name: "autostart"; Description: "Start BClick automatically when Windows starts"; GroupDescription: "Network & System:"; Flags: unchecked

[Files]
; Automatically install 64-bit build on 64-bit Windows
Source: "..\publish\v2.4-standalone-x64\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion; Check: Is64BitInstallMode
; Automatically install 32-bit build on 32-bit Windows
Source: "..\publish\v2.4-standalone-x86\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion; Check: not Is64BitInstallMode
; Include License and README
Source: "LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Comment: "Encrypted LAN Mouse, Keyboard & File Sharing"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon; Comment: "Encrypted LAN Mouse, Keyboard & File Sharing"

[Run]
; Add Windows Firewall rule for Private networks (TCP + UDP for BClick.exe)
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=""BClick LAN Sharing"""; Flags: runhidden; Tasks: firewall
Filename: "netsh"; Parameters: "advfirewall firewall add rule name=""BClick LAN Sharing"" dir=in action=allow program=""{app}\{#MyAppExeName}"" profile=private enable=yes"; Flags: runhidden; Tasks: firewall

; Optional elevated logon auto-start via Task Scheduler (avoids UAC prompt on boot)
Filename: "schtasks"; Parameters: "/Create /TN ""BClick AutoStart"" /TR ""\""{app}\{#MyAppExeName}\"""" /SC ONLOGON /RL HIGHEST /F"; Flags: runhidden; Tasks: autostart

; Offer to launch BClick after install
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName} now"; Flags: nowait postinstall skipifsilent shellexec

[UninstallRun]
; Clean up Firewall rule and AutoStart task on uninstall
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=""BClick LAN Sharing"""; Flags: runhidden; RunOnceId: "RemoveBClickFirewall"
Filename: "schtasks"; Parameters: "/Delete /TN ""BClick AutoStart"" /F"; Flags: runhidden; RunOnceId: "RemoveBClickAutoStart"

[Code]
function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo,
  MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
var
  ArchText: String;
begin
  if Is64BitInstallMode then
    ArchText := 'Detected System Architecture:' + NewLine + Space + '64-bit Windows (installing BClick x64)'
  else
    ArchText := 'Detected System Architecture:' + NewLine + Space + '32-bit Windows (installing BClick x86)';

  Result := ArchText + NewLine + NewLine;
  if MemoDirInfo <> '' then
    Result := Result + MemoDirInfo + NewLine + NewLine;
  if MemoTasksInfo <> '' then
    Result := Result + MemoTasksInfo + NewLine;
end;
