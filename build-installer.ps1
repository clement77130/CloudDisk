# Fabrique dist\CloudDisk-Installation-<version>.exe. Necessite Inno Setup 6 et le .msi officiel de WinFsp.
param([Parameter(Mandatory)][string]$WinFspMsi)
$ErrorActionPreference = 'Stop'
$signature = Get-AuthenticodeSignature $WinFspMsi
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'NAVIMATICS') { throw 'Le fichier WinFsp n''est pas signe par son editeur.' }
$iscc = "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 est introuvable : https://jrsoftware.org/isdl.php' }

# Dossier court : Inno Setup n'accepte pas les chemins de plus de 260 caracteres.
$work = Join-Path $env:TEMP ('cd-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory $work | Out-Null
try {
    $project = Join-Path $PSScriptRoot 'src\CloudDisk.App'
    Copy-Item (Join-Path $PSScriptRoot 'installer\*') $work
    Copy-Item (Join-Path $PSScriptRoot 'LICENSE'), (Join-Path $project 'CloudDisk.ico') $work
    Copy-Item $WinFspMsi (Join-Path $work 'winfsp.msi')
    # La cle de signature est creee au premier lancement, dans le profil de l'editeur (hors du projet).
    dotnet publish (Join-Path $PSScriptRoot 'tools\CloudDisk.Signer') -c Release -o "$work\signer" -v q --nologo
    if ($LASTEXITCODE) { throw 'La compilation de l''outil de signature a echoue.' }
    $publicKey = & "$work\signer\CloudDisk.Signer.exe" publique
    if ($LASTEXITCODE) { throw 'La cle de signature est inutilisable.' }
    dotnet publish $project -c Release -r win-x64 --self-contained -o "$work\app" -v q --nologo "-p:UpdatePublicKey=$publicKey"
    if ($LASTEXITCODE) { throw 'La compilation a echoue.' }
    $version = (Get-Item "$work\app\CloudDisk.exe").VersionInfo.FileVersion -replace '\.0$'
    & $iscc /Q "/DVersion=$version" "$work\CloudDisk.iss"
    if ($LASTEXITCODE) { throw 'Inno Setup a echoue.' }
    & "$work\signer\CloudDisk.Signer.exe" signer $version "$work\CloudDisk-Installation-$version.exe" "$work\mise-a-jour.txt"
    if ($LASTEXITCODE) { throw 'La signature a echoue.' }
    $dist = Join-Path $PSScriptRoot 'dist'
    New-Item -ItemType Directory -Force $dist | Out-Null
    Move-Item "$work\CloudDisk-Installation-$version.exe", "$work\mise-a-jour.txt" $dist -Force
    Get-Item "$dist\CloudDisk-Installation-$version.exe" | ForEach-Object { '{0} : {1:n1} Mo' -f $_.Name, ($_.Length / 1MB) }
}
finally { Remove-Item $work -Recurse }
