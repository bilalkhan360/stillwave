; Stillwave — Windows installer script (Inno Setup 6)
;
; Produces a self-contained installer that lays down:
;   - Stillwave.exe and the three WebView2 libraries it loads at runtime
;   - the bundled Python 3.12 runtime (FLAC decoding and MusicDL)
;   - Start Menu and optional desktop shortcuts
;   - a registered uninstaller under Apps & Features
;
; Build with:  ISCC.exe Stillwave.iss
; The compiled installer is written to ..\dist\Stillwave-Setup-<version>.exe

#define AppName "Stillwave"
#define AppVersion "1.10.0"
#define AppPublisher "bilalkhan360"
#define AppURL "https://github.com/bilalkhan360/stillwave"
#define AppExeName "Stillwave.exe"

[Setup]
AppId={{8F2C41B6-9D3E-4A17-B5C2-7E9D1A4F0C33}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}
AppUpdatesURL={#AppURL}
DefaultDirName={autopf}\Stillwave
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=no
OutputDir=..\dist
OutputBaseFilename=Stillwave-Setup-{#AppVersion}
SetupIconFile=..\Source\Assets\stillwave.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesInstallIn64BitMode=x64compatible
ArchitecturesAllowed=x64compatible
MinVersion=10.0
; The app keeps its own state in %LOCALAPPDATA%\Stillwave, and permanent
; downloads in a music folder beside the executable.
;
; PrivilegesRequiredOverridesAllowed lets the user pick a per-user install
; (no elevation, installs under %LOCALAPPDATA%\Programs) or a per-machine one
; (elevated, installs under Program Files). Both keep the Runtime\Python layout
; that the executable resolves at runtime.
PrivilegesRequiredOverridesAllowed=dialog commandline

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
english.WelcomeLabel2=Stillwave plays music from MusicBrainz, Funkwhale, the Internet Archive, 24bit.net, and YouTube. This installer bundles a Python runtime for lossless decoding and MusicDL search.
english.SelectDirLabel3=Install for all users (needs administrator rights) or for the current user only.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; Application and its WebView2 dependencies.
Source: "..\Stillwave.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\Microsoft.Web.WebView2.Core.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\Microsoft.Web.WebView2.Wpf.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\WebView2Loader.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\WebView2-LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion

; Bundled Python runtime. The path "Runtime\Python\python.exe" is compiled into
; the executable and resolved relative to the install folder, so it must keep
; this exact layout.
Source: "..\Runtime\Python\*"; DestDir: "{app}\Runtime\Python"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[Code]
{ Point the install folder at the right place for the chosen privilege level.
  A per-user install cannot write to Program Files, so it has to land under
  the user's own Programs folder instead. }
procedure CurStepChanged(CurStep: TSetupStep);
var
  Target: String;
begin
  if CurStep = ssInstall then
  begin
    if IsAdminInstallMode then
      Target := ExpandConstant('{commonpf}\Stillwave')
    else
      Target := ExpandConstant('{localappdata}\Programs\Stillwave');

    if DirExists(Target) then
      WizardForm.DirEdit.Text := Target;
  end;
end;
