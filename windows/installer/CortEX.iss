; Inno Setup script for CortEX for Windows.
; Build: ISCC.exe /DAppVersion=1.0.5 /DSourceDir=<publish folder> /DOutputDir=<folder> CortEX.iss
; Installs per user (no admin) into %LOCALAPPDATA%\Programs\CortEX by default; "Install for all users"
; can be chosen in the first dialog. Uninstall from Settings > Apps or the Start menu entry.

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\CortEX.Windows\bin\publish"
#endif
#ifndef OutputDir
  #define OutputDir "Output"
#endif

#define AppName "Cort:EX"
#define AppExe "CortEX.exe"
; file-system name (shortcuts, Start menu): ":" isn't allowed in file names
#define ShortName "CortEX"
#define ProgId "CortEX.GalleryArchive"

[Setup]
AppId={{8C5D2B1E-7F4A-4E2B-9C1D-3A6F0B7E2D41}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=CortEX
AppPublisherURL=https://github.com/Fettucciny/CortEX-private
AppSupportURL=https://github.com/Fettucciny/CortEX-private/releases
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\CortEX
DefaultGroupName={#ShortName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir={#OutputDir}
OutputBaseFilename=CortEX-Setup-{#AppVersion}-x64
SetupIconFile=..\CortEX.Windows\Assets\AppIcon.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
WizardStyle=modern
Compression=lzma2/ultra64
SolidCompression=yes
; close a running CortEX (and its WebView2 helpers) before replacing / removing files
CloseApplications=force
RestartApplications=no
ChangesAssociations=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#ShortName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#ShortName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; cortex:// links
Root: HKA; Subkey: "Software\Classes\cortex"; ValueType: string; ValueName: ""; ValueData: "URL:Cort:EX"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\cortex"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\cortex\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"",0"
Root: HKA; Subkey: "Software\Classes\cortex\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" ""%1"""
; .cortex gallery archives
Root: HKA; Subkey: "Software\Classes\.cortex"; ValueType: string; ValueName: ""; ValueData: "{#ProgId}"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\.cortex"; ValueType: string; ValueName: "Content Type"; ValueData: "application/x-cortex-gallery"
Root: HKA; Subkey: "Software\Classes\.cortex\OpenWithProgids"; ValueType: none; ValueName: "{#ProgId}"
Root: HKA; Subkey: "Software\Classes\{#ProgId}"; ValueType: string; ValueName: ""; ValueData: "Cort:EX Gallery Archive"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\{#ProgId}\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"",0"
Root: HKA; Subkey: "Software\Classes\{#ProgId}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" ""%1"""
; .zip: offered under "Open with" only
Root: HKA; Subkey: "Software\Classes\.zip\OpenWithProgids"; ValueType: none; ValueName: "{#ProgId}"; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[Code]
procedure RemoveUserShellKeys();
begin
  // the app re-registers cortex:// and .cortex in HKCU on every start, even when installed for all
  // users: remove the per-user copies as well
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\cortex');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\.cortex');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\{#ProgId}');
  RegDeleteValue(HKCU, 'Software\Classes\.zip\OpenWithProgids', '{#ProgId}');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep = usUninstall then
    RemoveUserShellKeys();
  if CurUninstallStep = usPostUninstall then
  begin
    DataDir := ExpandConstant('{localappdata}\CortEX');
    if DirExists(DataDir) and not UninstallSilent then
      if MsgBox('Also delete your Cort:EX settings, saved logins, history and image cache?' + #13#10 + #13#10 +
                'Downloaded galleries (in your download folder) are kept either way.',
                mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DelTree(DataDir, True, True, True);
  end;
end;
