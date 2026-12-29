# Compile puis lance les groupes de tests en parallele. Le test UDP passe seul, car le port est partage.
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'tests\CloudDisk.Tests'
dotnet build $project -v q --nologo | Select-Object -Unique -First 30
if ($LASTEXITCODE) { exit 1 }
$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$failed = $false
foreach ($group in @('Download_is_identical', 'FullyQualifiedName~FileTests&FullyQualifiedName!~Download_is_identical', 'FullyQualifiedName!~FileTests&FullyQualifiedName!~DiscoveryTests&FullyQualifiedName!~DriveTests', 'FullyQualifiedName~DriveTests'), @('DiscoveryTests')) {
    $jobs = $group | ForEach-Object { Start-Job { param($p, $f) [Console]::OutputEncoding = [Text.Encoding]::UTF8; dotnet test $p --no-build --nologo -v q --blame-hang-timeout 50s --filter $f; "code $LASTEXITCODE" } -ArgumentList $project, $_ }
    $output = $jobs | Wait-Job | Receive-Job 2>&1 | ForEach-Object { "$_" }
    $jobs | Remove-Job
    $output | Where-Object { $_ -match '\S' -and $_ -notmatch '^code|^S.rie|^Au total' }
    if (($output -match '^code 0$').Count -ne $group.Count) { $failed = $true }
}
if ($failed) { 'ECHEC'; exit 1 }
'TOUS LES TESTS PASSENT'
