; BClick Universal Windows Installer (Auto-detects 64-bit vs 32-bit Windows 10 & 11)
; Built with Inno Setup 6

#define MyAppName "BClick"
#ifndef MyAppVersion
  #define MyAppVersion "2.4.4"
#endif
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
var
  ExistingVersion: String;
  IsAutoUpgrade: Boolean;

function ParseVersionPart(var S: String): Integer;
var
  P: Integer;
  Part: String;
begin
  P := Pos('.', S);
  if P > 0 then
  begin
    Part := Copy(S, 1, P - 1);
    Delete(S, 1, P);
  end
  else
  begin
    Part := S;
    S := '';
  end;
  Result := StrToIntDef(Part, 0);
end;

// Returns >0 if V1 > V2, 0 if equal, <0 if V1 < V2
function CompareVersions(V1, V2: String): Integer;
var
  A, B, I: Integer;
begin
  Result := 0;
  for I := 1 to 4 do
  begin
    A := ParseVersionPart(V1);
    B := ParseVersionPart(V2);
    if A <> B then
    begin
      if A > B then Result := 1 else Result := -1;
      Exit;
    end;
  end;
end;

function GetInstalledVersion(var Ver: String): Boolean;
var
  SubKey: String;
begin
  SubKey := 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{B1C14E20-8F5A-4B9E-A3D1-9C2F7BClick240}_is1';
  Result := False;
  if IsWin64 and RegQueryStringValue(HKLM64, SubKey, 'DisplayVersion', Ver) then
    Result := True
  else if RegQueryStringValue(HKLM32, SubKey, 'DisplayVersion', Ver) then
    Result := True
  else if RegQueryStringValue(HKCU, SubKey, 'DisplayVersion', Ver) then
    Result := True;
end;

function InitializeSetup(): Boolean;
var
  Cmp: Integer;
  PromptMsg: String;
begin
  Result := True;
  IsAutoUpgrade := False;
  ExistingVersion := '';

  if GetInstalledVersion(ExistingVersion) then
  begin
    Cmp := CompareVersions('{#MyAppVersion}', ExistingVersion);
    if Cmp > 0 then
    begin
      // Installer is newer than installed version -> always overwrite automatically
      IsAutoUpgrade := True;
      Result := True;
    end
    else
    begin
      // Same or older version is being installed -> ask user whether to overwrite or stop
      if Cmp = 0 then
        PromptMsg := 'BClick v' + ExistingVersion + ' is already installed on this computer.' + #13#10 + #13#10 +
                     'Do you want to overwrite the existing installation?' + #13#10 +
                     'Click Yes to overwrite, or No to stop setup.'
      else
        PromptMsg := 'A newer version of BClick (v' + ExistingVersion + ') is already installed on this computer.' + #13#10 + #13#10 +
                     'Do you want to overwrite it with v{#MyAppVersion}?' + #13#10 +
                     'Click Yes to overwrite, or No to stop setup.';

      if MsgBox(PromptMsg, mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDNO then
        Result := False;
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  // Gracefully close any running BClick.exe so overwrite/upgrade never fails on a locked file
  Exec('taskkill.exe', '/F /IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Result := '';
end;

function InitializeUninstall(): Boolean;
var
  ResultCode: Integer;
begin
  // Close running BClick.exe before uninstalling so every file removes cleanly
  Exec('taskkill.exe', '/F /IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  AppDataDir, NetCacheDir, TransfersDir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    // Always remove settings, logs, and .NET single-file extraction cache leftovers
    AppDataDir := ExpandConstant('{userappdata}\BClick');
    if DirExists(AppDataDir) then
      DelTree(AppDataDir, True, True, True);

    NetCacheDir := ExpandConstant('{localappdata}\Temp\.net\BClick');
    if DirExists(NetCacheDir) then
      DelTree(NetCacheDir, True, True, True);

    // Ask before deleting the user's received files folder
    TransfersDir := ExpandConstant('{%USERPROFILE}\Downloads\BClick Transfers');
    if DirExists(TransfersDir) then
    begin
      if MsgBox('Do you also want to delete your received files folder?' + #13#10 + TransfersDir,
                mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        DelTree(TransfersDir, True, True, True);
      end;
    end;

    // Remove install directory if any stray files remain
    if DirExists(ExpandConstant('{app}')) then
      DelTree(ExpandConstant('{app}'), True, True, True);
  end;
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo,
  MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
var
  ArchText: String;
begin
  if Is64BitInstallMode then
    ArchText := 'Detected System Architecture:' + NewLine + Space + '64-bit Windows (installing BClick x64)'
  else
    ArchText := 'Detected System Architecture:' + NewLine + Space + '32-bit Windows (installing BClick x86)';

  if IsAutoUpgrade then
    ArchText := ArchText + NewLine + NewLine + 'Upgrade Mode:' + NewLine + Space +
      'Updating existing BClick v' + ExistingVersion + ' -> v{#MyAppVersion} (automatic overwrite)';

  Result := ArchText + NewLine + NewLine;
  if MemoDirInfo <> '' then
    Result := Result + MemoDirInfo + NewLine + NewLine;
  if MemoTasksInfo <> '' then
    Result := Result + MemoTasksInfo + NewLine;
end;
