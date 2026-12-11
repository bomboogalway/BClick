; BClick Universal Windows Installer (Auto-detects 64-bit vs 32-bit Windows 10 & 11)
; Built with Inno Setup 6

#define MyAppName "BClick"
#ifndef MyAppVersion
  #define MyAppVersion "2.5.1"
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
  IsUpdateMode: Boolean;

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
  PromptMsg: String;
begin
  Result := True;
  IsUpdateMode := False;
  ExistingVersion := '';

  if GetInstalledVersion(ExistingVersion) then
  begin
    PromptMsg := 'BClick v' + ExistingVersion + ' is already installed on this computer.' + #13#10 + #13#10 +
                 'Would you like to update it to v{#MyAppVersion}?' + #13#10 +
                 '(Click Yes to update now, or No to cancel.)';

    if MsgBox(PromptMsg, mbInformation, MB_YESNO or MB_DEFBUTTON1) = IDYES then
    begin
      IsUpdateMode := True;
      Result := True;
    end
    else
    begin
      Result := False;
    end;
  end;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  // In Update Mode, skip first-time install pages and jump straight to Ready to Update
  if IsUpdateMode then
  begin
    if (PageID = wpWelcome) or (PageID = wpLicense) or (PageID = wpSelectDir) or (PageID = wpSelectTasks) then
      Result := True;
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if not IsUpdateMode then Exit;

  if CurPageID = wpReady then
  begin
    WizardForm.PageNameLabel.Caption := 'Ready to Update BClick';
    WizardForm.PageDescriptionLabel.Caption := 'Setup is ready to update your existing BClick v' + ExistingVersion + ' to v{#MyAppVersion}.';
    WizardForm.NextButton.Caption := '&Update';
  end
  else if CurPageID = wpInstalling then
  begin
    WizardForm.PageNameLabel.Caption := 'Updating BClick';
    WizardForm.PageDescriptionLabel.Caption := 'Please wait while Setup updates BClick to v{#MyAppVersion}...';
  end
  else if CurPageID = wpFinished then
  begin
    WizardForm.FinishedHeadingLabel.Caption := 'BClick Update Complete';
    WizardForm.FinishedLabel.Caption := 'BClick has been updated from v' + ExistingVersion + ' to v{#MyAppVersion}. All your settings and pairing configuration have been preserved.' + #13#10 + #13#10 + 'Click Finish to exit.';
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

  if IsUpdateMode then
    ArchText := 'Action:' + NewLine + Space + 'Update BClick v' + ExistingVersion + ' -> v{#MyAppVersion}' +
      NewLine + NewLine + ArchText;

  Result := ArchText + NewLine + NewLine;
  if MemoDirInfo <> '' then
    Result := Result + MemoDirInfo + NewLine + NewLine;
  if (not IsUpdateMode) and (MemoTasksInfo <> '') then
    Result := Result + MemoTasksInfo + NewLine;
end;
