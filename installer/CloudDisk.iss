; Installateur de CloudDisk. Compilé par build-installer.ps1, qui réunit d'abord tous les fichiers dans un même dossier.
; En ligne de commande, /CURRENTUSER installe sans droits d'administrateur, donc sans pare-feu ni WinFsp.

[Setup]
AppId={{7C0B6C0E-5B0F-4E0B-9C55-3E1D5A6F2C41}
AppName=CloudDisk
AppVersion={#Version}
AppPublisher=Les auteurs de CloudDisk
DefaultDirName={autopf}\CloudDisk
DisableProgramGroupPage=yes
DisableDirPage=yes
LicenseFile=LICENSE
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19044
; Même nom que dans App.xaml.cs : demande de fermer CloudDisk avant de remplacer ou de retirer ses fichiers.
AppMutex=CloudDisk-en-cours
WizardStyle=modern
SetupIconFile=CloudDisk.ico
UninstallDisplayIcon={app}\CloudDisk.exe
Compression=lzma2/max
SolidCompression=yes
OutputDir=.
OutputBaseFilename=CloudDisk-Installation-{#Version}

[Languages]
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"

[Tasks]
Name: "lecteur"; Description: "Afficher l'autre ordinateur dans « Ce PC » (installe WinFsp, le composant libre qui crée ce lecteur)"; GroupDescription: "Composants :"; Check: NeedsWinFsp
Name: "parefeu"; Description: "Autoriser les ordinateurs de mon réseau privé à trouver CloudDisk (pare-feu Windows)"; GroupDescription: "Composants :"; Check: IsAdminInstallMode
Name: "bureau"; Description: "Créer un raccourci sur le Bureau"; GroupDescription: "Raccourcis :"

[Files]
Source: "app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs
Source: "LICENSE"; DestDir: "{app}"; DestName: "Licence.txt"; Flags: ignoreversion
Source: "Composants tiers.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "winfsp.msi"; DestDir: "{tmp}"; Flags: deleteafterinstall; Tasks: lecteur

[Icons]
Name: "{autoprograms}\CloudDisk"; Filename: "{app}\CloudDisk.exe"
Name: "{autodesktop}\CloudDisk"; Filename: "{app}\CloudDisk.exe"; Tasks: bureau

[Run]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""CloudDisk"""; Flags: runhidden; Tasks: parefeu
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""CloudDisk"" dir=in action=allow program=""{app}\CloudDisk.exe"" profile=private,domain remoteip=localsubnet"; Flags: runhidden; Tasks: parefeu
; Cable branche directement entre deux PC : Windows le classe en reseau public. Seules ses adresses automatiques sont ouvertes.
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""CloudDisk"" dir=in action=allow program=""{app}\CloudDisk.exe"" profile=public localip=169.254.0.0/16 remoteip=169.254.0.0/16"; Flags: runhidden; Tasks: parefeu
Filename: "{app}\CloudDisk.exe"; Description: "Ouvrir CloudDisk"; Flags: nowait postinstall skipifsilent runasoriginaluser

; Après une mise à jour lancée par CloudDisk lui-même.
Filename: "{app}\CloudDisk.exe"; Flags: nowait runasoriginaluser; Check: MustReopen

[UninstallRun]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""CloudDisk"""; Flags: runhidden; RunOnceId: "ParefeuCloudDisk"; Check: IsAdminInstallMode

[Code]
var
  RestartNeeded: Boolean;

function MustReopen: Boolean;
begin
  Result := ExpandConstant('{param:RELANCER|0}') = '1';
end;

// Vrai si WinFsp est absent, ou trop ancien pour CloudDisk (2.1 au minimum).
function NeedsWinFsp: Boolean;
var
  Folder: String;
  Version: Int64;
begin
  Result := IsAdminInstallMode;
  if Result and RegQueryStringValue(HKLM32, 'SOFTWARE\WinFsp', 'InstallDir', Folder) then
    if GetPackedVersion(AddBackslash(Folder) + 'bin\winfsp-x64.dll', Version) then
      Result := ComparePackedVersion(Version, PackVersionComponents(2, 1, 0, 0)) < 0;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('lecteur') then
  begin
    if not Exec(ExpandConstant('{sys}\msiexec.exe'), '/i "' + ExpandConstant('{tmp}\winfsp.msi') + '" /qn /norestart', '', SW_HIDE, ewWaitUntilTerminated, Code) then
      Code := -1;
    Log('WinFsp : code ' + IntToStr(Code));
    if Code = 3010 then
      RestartNeeded := True
    else if Code <> 0 then
      SuppressibleMsgBox('Le composant WinFsp n''a pas pu être installé (code ' + IntToStr(Code) + ').' + #13#10#13#10 +
        'CloudDisk fonctionnera, mais l''autre ordinateur n''apparaîtra pas dans « Ce PC ». Relancez l''installation pour réessayer.', mbError, MB_OK, IDOK);
  end;
end;

function NeedRestart: Boolean;
begin
  Result := RestartNeeded;
end;
