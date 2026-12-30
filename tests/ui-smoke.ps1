# Essai de bout en bout : deux instances de CloudDisk sur ce PC (hote et client), pilotees par UI Automation.
# N'ecoute que sur la boucle locale. Les captures vont dans -Out.
param([Parameter(Mandatory)][string]$Out, [string]$Theme = 'Light', [string]$Exe)
$ErrorActionPreference = 'Stop'
if (-not $Exe) { $Exe = Join-Path (Split-Path $PSScriptRoot) 'src\CloudDisk.App\bin\Debug\net10.0-windows\CloudDisk.exe' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type -ReferencedAssemblies System.Drawing @'
using System; using System.Drawing; using System.Runtime.InteropServices;
public static class Shot {
  struct R { public int L, T, Ri, B; }
  [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out R r);
  [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessageW(IntPtr h, uint m, IntPtr w, string l);
  [DllImport("user32.dll")] public static extern bool PostMessageW(IntPtr h, uint m, IntPtr w, IntPtr l);
  public static void Take(IntPtr h, string file) {
    R r; GetWindowRect(h, out r);
    using (var b = new Bitmap(r.Ri - r.L, r.B - r.T)) {
      using (var g = Graphics.FromImage(b)) { var dc = g.GetHdc(); PrintWindow(h, dc, 2); g.ReleaseHdc(dc); }
      b.Save(file);
    }
  }
}
'@
[void][Shot]::SetProcessDPIAware()
$A = [Windows.Automation.AutomationElement]
New-Item -ItemType Directory -Force $Out | Out-Null
$run = Join-Path $Out ('run-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$docs = Join-Path $run 'Documents'
New-Item -ItemType Directory -Force "$run\hote", "$run\client", "$docs\Vacances" | Out-Null
Set-Content "$docs\bonjour.txt" 'Bonjour'
Copy-Item "$env:SystemRoot\System32\whoami.exe" "$docs\outil.exe"
Set-Content "$docs\Vacances\plage.jpg" 'x'
@{ DeviceName = 'PC-Salon'; Theme = $Theme; Shares = @(@{ Id = 'docs'; Name = 'Documents'; Path = $docs }) } | ConvertTo-Json -Depth 4 | ForEach-Object { [IO.File]::WriteAllText("$run\hote\config.json", $_) }
@{ DeviceName = 'PC-Portable'; Theme = $Theme } | ConvertTo-Json | ForEach-Object { [IO.File]::WriteAllText("$run\client\config.json", $_) }

function Start-Disk($data) {
    $env:CLOUDDISK_DATA = $data; $env:CLOUDDISK_DEV = '1'
    Start-Process $exe -PassThru
}
function Wait-For([scriptblock]$Get, $What) {
    for ($i = 0; $i -lt 60; $i++) { $r = & $Get; if ($r) { return $r }; Start-Sleep -Milliseconds 200 }
    throw "Introuvable : $What"
}
function Find-In($root, $name, $type) {
    $c = New-Object Windows.Automation.PropertyCondition $A::NameProperty, $name
    if ($type) { $c = New-Object Windows.Automation.AndCondition $c, (New-Object Windows.Automation.PropertyCondition $A::ControlTypeProperty, ([Windows.Automation.ControlType]::$type)) }
    $root.FindFirst('Descendants', $c)
}
function Get-Main($p) { Get-Dialog $p 'Paramètres' }
function Click($root, $name) {
    $b = Wait-For { $x = Find-In $root $name 'Button'; if ($x -and $x.Current.IsEnabled) { $x } } $name
    # Un bouton qui ouvre une fenetre modale ne doit pas bloquer le script.
    $b.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Get-Value($root, $name) { (Wait-For { Find-In $root $name 'Edit' } $name).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern) }
function Get-Dialog($p, $button) {
    $c = New-Object Windows.Automation.PropertyCondition $A::ProcessIdProperty, $p.Id
    Wait-For { $A::RootElement.FindAll('Children', $c) | Where-Object { Find-In $_ $button 'Button' } | Select-Object -First 1 } "dialogue $button"
}
function Save-Shot($root, $name) { Start-Sleep -Milliseconds 500; [Shot]::Take([IntPtr]$root.Current.NativeWindowHandle, (Join-Path $Out "$Theme-$name.png")) }
function Select-Row($root, $name) {
    $t = Wait-For { Find-In (Find-In $root 'Contenu du dossier') $name } $name
    $w = [Windows.Automation.TreeWalker]::ControlViewWalker
    while ($t -and $t.Current.ControlType.ProgrammaticName -notmatch 'DataItem|ListItem') { $t = $w.GetParent($t) }
    $t.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
}
function Has-Text($root, $pattern) {
    $c = New-Object Windows.Automation.PropertyCondition $A::ControlTypeProperty, ([Windows.Automation.ControlType]::Text)
    foreach ($t in $root.FindAll('Descendants', $c)) { if ($t.Current.Name -match $pattern) { return $t.Current.Name } }
}

$hostApp = Start-Disk "$run\hote"
$clientApp = Start-Disk "$run\client"
$code = 1
try {
    $h = Get-Main $hostApp; $c = Get-Main $clientApp
    Save-Shot $h '1-accueil'
    Click $h 'Partager mon ordinateur'
    Click $h 'Activer le partage'
    $value = (Get-Value $h "Code d'accès").Current.Value
    'code affiche : ' + ($value -match '^\w{4}-\w{4}-\w{4}$')
    # L'alerte doit suivre le vrai reglage de Windows sur ce PC.
    $public = [bool](Get-NetConnectionProfile | Where-Object { $_.NetworkCategory -eq 'Public' -and $_.IPv4Connectivity -eq 'Internet' })
    'alerte reseau public : ' + ([bool](Has-Text $h 'comme un r.seau public') -eq $public) + " (public=$public)"
    Save-Shot $h '2-partage'

    Click $c 'Accéder à un autre ordinateur'
    $last = $value.Substring(13); $wrong = $value.Substring(0, 13) + $(if ($last -eq '0') { '1' } else { '0' })
    (Get-Value $c "Code d'accès").SetValue($wrong)
    Click $c 'Se connecter'
    'mauvais code : ' + (Wait-For { Has-Text $c 'incorrect' } 'message code incorrect')
    (Get-Value $c "Code d'accès").SetValue($value)
    Click $c 'Se connecter'
    $d = Get-Dialog $hostApp 'Accepter'
    'attente : ' + (Wait-For { Has-Text $c 'accord' } 'message attente')
    Save-Shot $c '3-attente'
    Save-Shot $d '4-demande'
    Click $d 'Accepter'

    Wait-For { Find-In $c 'Contenu du dossier' } 'explorateur' | Out-Null
    Select-Row $c 'Documents'; Click $c 'Ouvrir'
    Select-Row $c 'bonjour.txt'
    Save-Shot $c '5-explorateur'
    'lecture seule, boutons actifs : supprimer={0} renommer={1} telecharger={2}' -f (Find-In $c 'Supprimer' 'Button').Current.IsEnabled, (Find-In $c 'Renommer' 'Button').Current.IsEnabled, (Find-In $c 'Transfert rapide vers ce PC…' 'Button').Current.IsEnabled
    'hote : ' + (Wait-For { Has-Text $h 'depuis' } 'appareil connecte')
    Save-Shot $h '6-connecte'

    # Transfert rapide d'un dossier entier, avec la vraie fenetre de choix de Windows.
    New-Item -ItemType Directory "$run\recu" | Out-Null
    Select-Row $c 'Vacances'; Click $c 'Transfert rapide vers ce PC…'
    # Les deux controles classiques de cette fenetre n'ont pas de modele UI Automation : messages Windows directs.
    function Select-Folder($title, $path) {
        $pick = Wait-For { $c.FindAll('Descendants', (New-Object Windows.Automation.PropertyCondition $A::ControlTypeProperty, ([Windows.Automation.ControlType]::Window))) | Where-Object { $_.Current.Name -like $title } | Select-Object -First 1 } 'choix du dossier'
        function Get-Classic($id) { [IntPtr](Wait-For { $pick.FindAll('Descendants', (New-Object Windows.Automation.PropertyCondition $A::AutomationIdProperty, $id)) | Where-Object { $_.Current.ClassName -in 'Edit', 'Button' } | Select-Object -First 1 } "controle $id").Current.NativeWindowHandle }
        $setText = 0xC; $click = 0xF5
        [void][Shot]::SendMessageW((Get-Classic '1152'), $setText, [IntPtr]::Zero, $path)
        [void][Shot]::PostMessageW((Get-Classic '1'), $click, [IntPtr]::Zero, [IntPtr]::Zero)
    }
    Select-Folder 'O* copier les fichiers*' "$run\recu"
    'transfert rapide : ' + (Wait-For { Has-Text $c '^Termin.*fichier' } 'fin du transfert') + ', recu=' + (Test-Path "$run\recu\Vacances\plage.jpg")
    Save-Shot $c '5b-transfert'
    # Mise a jour de cette copie : la photo change sur l'hote.
    Set-Content "$docs\Vacances\plage.jpg" 'nouvelle version'
    Select-Row $c 'Vacances'; Click $c 'Mettre à jour un dossier copié…'
    Select-Folder 'O* se trouve votre copie*' "$run\recu\Vacances"
    Wait-For { Has-Text $c 'gard.s\.$' } 'confirmation' | Out-Null
    Save-Shot $c '5d-mise-a-jour'; Click $c 'Mettre à jour la copie'
    'mise a jour : ' + (Wait-For { Has-Text $c '^Termin.*jour' } 'fin de la mise a jour') + ', contenu=' + (Get-Content "$run\recu\Vacances\plage.jpg")
    # Test de vitesse : 5 s de reseau, puis 3 s de disque.
    Click $c 'Tester la vitesse'; Start-Sleep 8
    'test de vitesse : ' + ((Wait-For { Has-Text $c '^Liaison entre' } 'resultat du test') -replace '\s+', ' ')
    Save-Shot $c '5c-vitesse'; Click $c 'OK'
    # Le lecteur, vu par Windows lui-meme.
    $button = Wait-For { $c.FindAll('Descendants', (New-Object Windows.Automation.PropertyCondition $A::ControlTypeProperty, ([Windows.Automation.ControlType]::Button))) | Where-Object { $_.Current.Name -match '^Ouvrir (\w:) dans Windows' } } 'bouton du lecteur'
    $letter = $button.Current.Name.Substring(7, 2)
    $shell = New-Object -ComObject Shell.Application
    $thisPc = { $shell.NameSpace(17).Items() | Where-Object { $_.Path -eq "$letter\" } }
    'dans « Ce PC » : ' + (Wait-For $thisPc 'lecteur dans Ce PC').Name
    New-Item -ItemType Directory "$run\copie" | Out-Null
    $shell.NameSpace("$run\copie").CopyHere($shell.NameSpace("$letter\Documents").ParseName('bonjour.txt'), 0x614)
    'copie par l''Explorateur : ' + (Wait-For { if (Test-Path "$run\copie\bonjour.txt") { Get-Content "$run\copie\bonjour.txt" } } 'fichier copie')
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $window = Wait-For { $shell.Windows() | Where-Object { $_.LocationURL -like "file:///$letter*" } | Select-Object -First 1 } 'fenetre Explorateur'
    Start-Sleep -Milliseconds 1500
    [Shot]::Take([IntPtr]$window.HWND, (Join-Path $Out "$Theme-9-explorateur-windows.png"))
    $window.Quit()
    # Lancement par Windows (ShellExecute), comme un double-clic : refuse, puis accepte des que la case est cochee.
    function Start-Tool { try { (Start-Process "$letter\Documents\outil.exe" -WindowStyle Hidden -Wait -PassThru -ErrorAction Stop).ExitCode } catch { 'refuse' } }
    'programme, case decochee : ' + (Start-Tool)
    Click $c 'Paramètres'
    # Vraie touche Espace : Toggle() d'UI Automation ne declenche pas l'evenement Click de WPF.
    $box = Wait-For { Find-In $c 'Autoriser le lancement de jeux et de programmes depuis ce lecteur' 'CheckBox' } 'reglage programmes'
    Add-Type -AssemblyName System.Windows.Forms
    $c.SetFocus(); $box.SetFocus(); Start-Sleep -Milliseconds 300
    if ($A::FocusedElement.Current.Name -ne $box.Current.Name) { throw 'Introuvable : focus du reglage' }
    [Windows.Forms.SendKeys]::SendWait(' ')
    Click $c 'Autoriser'
    'programmes autorises : ' + (Wait-For { (Get-Content "$run\client\config.json" -Raw | ConvertFrom-Json).DriveAllowsPrograms } 'reglage enregistre')
    'programme, case cochee pendant la connexion : code ' + (Wait-For { if ((Start-Tool) -eq 0) { '0' } } 'programme lance depuis le lecteur')
    Save-Shot $c '8-parametres'
    Click $c "Retour à l'accueil"
    Click $c 'Accéder à un autre ordinateur'
    Click $h "Retirer l'accès"
    # Le bouton de la page porte le meme nom : on cherche la fenetre de confirmation, avec son bouton Annuler.
    $confirm = Wait-For { Find-In $h 'Annuler' 'Button' } 'confirmation'
    $window = [Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($confirm)
    Click $window "Retirer l'accès"
    'client : ' + (Wait-For { Has-Text $c 'coup' } 'coupure')
    'lecteur retire : ' + (Wait-For { -not (Test-Path "$letter\") } 'retrait du lecteur')
    Click $c 'Se reconnecter'
    'reconnexion : ' + (Wait-For { Has-Text $c 'plus autoris' } 'refus')
    Save-Shot $c '7-revoque'
    $code = 0
    'PARCOURS COMPLET'
}
finally {
    foreach ($p in $hostApp, $clientApp) { if (-not $p.HasExited) { $p.Kill() } }
    foreach ($log in "$run\hote\journal.log", "$run\client\journal.log") { if (Test-Path $log) { Get-Content $log -Encoding UTF8 } }
}
exit $code
