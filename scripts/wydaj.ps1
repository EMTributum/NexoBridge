<#
  Wydanie NexoBridge do wdrozenia na serwer - uruchamiane na EMT-APL-RDS (tu jest repo i biblioteki nexo):

      powershell -ExecutionPolicy Bypass -File C:\Automatyzacja\NexoBridge\scripts\wydaj.ps1

  Co robi:
   1. Pilnuje, zeby budowac z aktualnego kodu: w repo mostu i archiwizatora pobiera zmiany z origin, odmawia przy
      niezapisanych zmianach albo niewypchnietych commitach, a gdy repo jest za origin - robi git pull (tylko fast-forward).
   2. Puszcza testy mostu, buduje most (Release -> bin\Release ze spisem kontrolnym) i archiwizator (dotnet publish).
      Most i archiwizator zawsze ida razem, bo na serwerze dziela jeden folder bibliotek nexo (C:\EMTApp\NexoDLLs).
   3. Sklada wydanie w C:\Automatyzacja\Wydania\NexoBridge (jedno, nadpisywane):
        most\              - paczka mostu (bin\Release)
        archiwizacja\      - program archiwizatora (bez .env, s3.json, logs, temp - to pliki serwera)
        aktualizuj-nexobridge.ps1, "Aktualizuj NexoBridge.cmd", WYDANIE.txt
      Wydanie powstaje obok i podmienia stare dopiero na koncu, wiec serwer nigdy nie pobierze polowy.

  Serwer pobiera je skrotem "Aktualizuj NexoBridge" z pulpitu (robocopy z \\EMT-APL-RDS\C$\Automatyzacja\Wydania\NexoBridge).
  -BezTestow tylko w awarii (np. pilna podmiana bibliotek nexo); -BezGit tylko do testow skryptu.
#>
param(
    [string]$RepoMostu = 'C:\Automatyzacja\NexoBridge',
    [string]$RepoArchiwizatora = 'C:\Automatyzacja\NexoAchiwizacja',
    [string]$Wydania = 'C:\Automatyzacja\Wydania',
    [switch]$BezTestow,
    [switch]$BezGit
)

$ErrorActionPreference = 'Stop'

function Przerwij([string]$tekst) {
    Write-Host ""
    Write-Host "PRZERWANO: $tekst" -ForegroundColor Red
    exit 1
}

function Uruchom([string]$opis, [scriptblock]$polecenie) {
    Write-Host "== $opis"
    & $polecenie
    if ($LASTEXITCODE -ne 0) { Przerwij "$opis - blad (kod $LASTEXITCODE), szczegoly wyzej." }
}

# Repo ma byc dokladnie na origin/<galaz>: bez lokalnych zmian i bez niewypchnietych commitow; gdy jest za - pull.
function Synchronizuj-Repo([string]$repo) {
    if (-not (Test-Path (Join-Path $repo '.git'))) { Przerwij "$repo nie jest repozytorium git." }
    $galaz = (& git -C $repo rev-parse --abbrev-ref HEAD).Trim()
    if ($galaz -notin @('main', 'master')) { Przerwij "$repo jest na galezi '$galaz' - wydanie buduje sie tylko z main/master." }
    & git -C $repo fetch --quiet origin
    if ($LASTEXITCODE -ne 0) { Przerwij "nie udalo sie pobrac zmian z origin dla $repo." }
    $zmiany = @(& git -C $repo status --porcelain --untracked-files=no)
    if ($zmiany.Count -gt 0) {
        Przerwij ("$repo ma niezapisane zmiany - zapisz je (commit + push) albo odloz, zanim zbudujesz wydanie:`n   " + ($zmiany -join "`n   "))
    }
    $przed = [int](& git -C $repo rev-list --count "origin/$galaz..HEAD")
    if ($przed -gt 0) { Przerwij "$repo ma $przed niewypchnietych commitow - najpierw git push." }
    $za = [int](& git -C $repo rev-list --count "HEAD..origin/$galaz")
    if ($za -gt 0) {
        Write-Host "   $repo jest $za commitow za origin/$galaz - pobieram (git pull --ff-only)."
        & git -C $repo pull --ff-only --quiet
        if ($LASTEXITCODE -ne 0) { Przerwij "git pull w $repo nie powiodl sie." }
    }
    $commit = (& git -C $repo rev-parse --short HEAD).Trim()
    Write-Host "   $repo = origin/$galaz ($commit)"
    return $commit
}

$folderMostu = Join-Path $RepoMostu 'NexoBridge'
$paczkaMostu = Join-Path $folderMostu 'bin\Release'
$folderArchiwizatora = Join-Path $RepoArchiwizatora 'NexoAchiwizacja'
$publishArchiwizatora = Join-Path $folderArchiwizatora 'bin\Release\net8.0-windows10.0.17763.0\win-x64\publish'
$plikiSerweraArchiwizatora = @('.env', 's3.json')

Write-Host "== Kod"
if ($BezGit) {
    Write-Host "   -BezGit: buduje z tego, co jest na dysku (tylko do testow skryptu)."
    $commitMostu = (& git -C $RepoMostu rev-parse --short HEAD).Trim()
    $commitArchiwizatora = (& git -C $RepoArchiwizatora rev-parse --short HEAD).Trim()
}
else {
    $commitMostu = Synchronizuj-Repo $RepoMostu
    $commitArchiwizatora = Synchronizuj-Repo $RepoArchiwizatora
}

if (-not $BezTestow) {
    Uruchom 'Testy mostu' { dotnet test (Join-Path $RepoMostu 'NexoBridge.Tests') -c Release -v q -nologo -clp:ErrorsOnly }
}
Uruchom 'Budowanie mostu (Release)' { dotnet build $folderMostu -c Release -v q -nologo -clp:ErrorsOnly }
Uruchom 'Budowanie archiwizatora (publish)' { dotnet publish $folderArchiwizatora -c Release -v q -nologo -clp:ErrorsOnly }

foreach ($p in $plikiSerweraArchiwizatora) {
    if (Test-Path (Join-Path $publishArchiwizatora $p)) { Przerwij "w publish archiwizatora jest plik serwera $p - nie moze trafic do wydania." }
}

$cel = Join-Path $Wydania 'NexoBridge'
$nowe = "$cel.nowe"
if (Test-Path $nowe) { Remove-Item $nowe -Recurse -Force }
New-Item -ItemType Directory -Path $nowe -Force | Out-Null

Write-Host "== Skladanie wydania"
robocopy $paczkaMostu (Join-Path $nowe 'most') /E /MT:16 /R:1 /W:1 /NP /NFL /NDL /NJH /NJS | Out-Null
if ($LASTEXITCODE -ge 8) { Przerwij "kopiowanie paczki mostu do wydania nie powiodlo sie (robocopy $LASTEXITCODE)." }
robocopy $publishArchiwizatora (Join-Path $nowe 'archiwizacja') /E /R:1 /W:1 /NP /NFL /NDL /NJH /NJS /XD logs temp | Out-Null
if ($LASTEXITCODE -ge 8) { Przerwij "kopiowanie archiwizatora do wydania nie powiodlo sie (robocopy $LASTEXITCODE)." }
& (Join-Path $RepoMostu 'scripts\inwentarz-serwera.ps1') -Root (Join-Path $nowe 'archiwizacja') -Out (Join-Path $nowe 'spis-archiwizacji.csv') -WymagajSum *> $null
Copy-Item (Join-Path $RepoMostu 'scripts\aktualizuj-nexobridge.ps1') $nowe
Copy-Item (Join-Path $RepoMostu 'scripts\Aktualizuj NexoBridge.cmd') $nowe

$sfera = ((Get-Item (Join-Path $nowe 'most\NexoDLLs\InsERT.Moria.Sfera.dll')).VersionInfo.ProductVersion -split '\+')[0]
@(
    "Wydanie NexoBridge $(Get-Date -Format 'yyyy-MM-dd HH:mm') na $env:COMPUTERNAME",
    "Most: commit $commitMostu",
    "Archiwizator: commit $commitArchiwizatora",
    "Biblioteki nexo (Sfera): $sfera"
) | Set-Content -Path (Join-Path $nowe 'WYDANIE.txt') -Encoding UTF8

if (Test-Path $cel) { Remove-Item $cel -Recurse -Force }
Rename-Item $nowe (Split-Path $cel -Leaf)

$mb = [math]::Round(((Get-ChildItem $cel -Recurse -File | Measure-Object Length -Sum).Sum / 1MB))
Write-Host ""
Write-Host "Wydanie gotowe: $cel ($mb MB)" -ForegroundColor Green
Get-Content (Join-Path $cel 'WYDANIE.txt') | ForEach-Object { Write-Host "   $_" }
Write-Host "Na serwerze EMT-SQL kliknij skrot 'Aktualizuj NexoBridge' na pulpicie."
