<#
  Konczy budowanie wersji Release: sprawdza, czy bin\Release jest kompletna paczka do skopiowania do C:\EMTApp
  na serwerze, i dopisuje do niej opis wersji i spis kontrolny (wydanie sklada scripts\wydaj.ps1).
  Uruchamiane automatycznie przez NexoBridge.csproj po budowaniu Release (dotnet build -c Release).
  Blad tutaj = blad budowania, z lista brakow.

  W paczce NIE moze byc plikow, ktore serwer ma wlasne i ktorych nie wolno nadpisac:
  .env, employee-mappings.json, rcp-import-state.json, poczekalnia-baseline.json.
#>
param(
    [Parameter(Mandatory = $true)][string]$Folder
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$zrodloNexo = Join-Path $repo 'NexoBridge\NexoDLLs'

$plikiSerwera = @('.env', 'employee-mappings.json', 'rcp-import-state.json', 'poczekalnia-baseline.json')

# Bez tych plikow konkretne funkcje mostu nie dzialaja.
$wymagane = @(
    'NexoBridge.exe',
    'NexoBridge.dll',
    'NexoBridge.deps.json',
    'NexoBridge.runtimeconfig.json',
    'Logistyka\SchemyEFaktur.zip',
    'Deklaracje\SchemyEDeklaracji.zip',
    'KontrolaSkarbowa\SchemyJPK.zip',
    'Schemas\Sledz.xsd',
    'NexoDLLs\InsERT.Moria.Sfera.dll',
    'NexoDLLs\InsERT.Mox.DataModeling.Abstractions.dll',
    'NexoDLLs\InsERT.WebServices.Client.KSeF2.CollectiveIdentifiers.dll',
    'NexoDLLs\InsERT.WebServices.Extensions.Http.dll'
)

$bledy = @()
foreach ($w in $wymagane) {
    if (-not (Test-Path (Join-Path $Folder $w))) { $bledy += "brak $w" }
}
$ileZrodlo = (Get-ChildItem $zrodloNexo -Recurse -File).Count
$ilePaczka = @(Get-ChildItem (Join-Path $Folder 'NexoDLLs') -Recurse -File -ErrorAction SilentlyContinue).Count
if ($ileZrodlo -ne $ilePaczka) { $bledy += "NexoDLLs: w paczce $ilePaczka plikow, w $zrodloNexo $ileZrodlo" }
foreach ($p in $plikiSerwera) {
    if (Test-Path (Join-Path $Folder $p)) { $bledy += "w paczce jest plik serwera $p (nadpisalby serwerowy)" }
}
# Biblioteki nexo maja byc w NexoDLLs - stare kopie obok programu rozjezdzaja sie z NexoDLLs po aktualizacji nexo.
# Wyjatek: wydruk faktury (PDF do maila, InvoiceDeliveryService) kompiluje wzorzec Stimulsoft z odwolaniami do tych
# bibliotek i szuka ich PLIKOW w folderze programu, nie w NexoDLLs (17.12: "Could not find file
# 'C:\EMTApp\InsERT.Moria.PolaWlasne.dll'"). Lista ustalona w NexoBridgeKonsola --faktura-mail na ukladzie serwera
# (FS standard(nowy)). Kopiujemy je tu z NexoDLLs przy kazdym budowaniu, wiec zawsze sa w tej samej wersji.
$bibliotekiWydrukuObokProgramu = @(
    'InsERT.Moria.API.dll',
    'InsERT.Mox.Core.dll',
    'InsERT.Moria.ModelDanych.dll',
    'InsERT.Moria.PolaWlasne.dll',
    'InsERT.Moria.Narzedzia.dll',
    'InsERT.Mox.EntityFrameworkSupport.dll',
    'InsERT.Mox.EntityFramework.Core.dll'
)
foreach ($b in $bibliotekiWydrukuObokProgramu) {
    $zrodlo = Join-Path $Folder "NexoDLLs\$b"
    if (Test-Path $zrodlo) { Copy-Item $zrodlo (Join-Path $Folder $b) -Force } else { $bledy += "brak NexoDLLs\$b (potrzebna obok programu do wydruku faktury)" }
}
$kopieObokProgramu = @(Get-ChildItem $Folder -Filter 'InsERT.*.dll' -File | Where-Object { $bibliotekiWydrukuObokProgramu -notcontains $_.Name })
if ($kopieObokProgramu.Count -gt 0) { $bledy += "obok programu lezy $($kopieObokProgramu.Count) bibliotek InsERT.* spoza listy wydruku (powinny byc tylko w NexoDLLs)" }
if ($bledy.Count -gt 0) {
    Write-Host ("Paczka w $Folder jest niekompletna:`n - " + ($bledy -join "`n - "))
    exit 1
}

$commit = (& git -C $repo rev-parse --short HEAD 2>$null)
$zmiany = @(& git -C $repo status --porcelain 2>$null).Count
$opisCommita = "Commit: $commit"
if ($zmiany -gt 0) { $opisCommita += " (+ $zmiany niezacommitowanych zmian w repo)" }
$sfera = (Get-Item (Join-Path $Folder 'NexoDLLs\InsERT.Moria.Sfera.dll')).LastWriteTime.ToString('yyyy-MM-dd')
@(
    "NexoBridge zbudowany $(Get-Date -Format 'yyyy-MM-dd HH:mm') na $env:COMPUTERNAME",
    $opisCommita,
    "Biblioteki nexo (InsERT.Moria.Sfera.dll) z dnia: $sfera",
    "Wdrozenie: scripts\wydaj.ps1 sklada wydanie, na serwerze skrot 'Aktualizuj NexoBridge' z pulpitu."
) | Set-Content -Path (Join-Path $Folder 'WERSJA.txt') -Encoding UTF8

& (Join-Path $PSScriptRoot 'inwentarz-serwera.ps1') -Root $Folder -Out (Join-Path $Folder 'spis-paczki.csv') -WymagajSum | Out-Null
Remove-Item (Join-Path $Folder 'wdroz-paczke.ps1') -ErrorAction SilentlyContinue  # dawny skrypt wdrozenia, zastapiony przez aktualizuj-nexobridge.ps1
Copy-Item (Join-Path $PSScriptRoot 'inwentarz-serwera.ps1') $Folder -Force

$mb = [math]::Round(((Get-ChildItem $Folder -Recurse -File | Measure-Object Length -Sum).Sum / 1MB))
Write-Host "Paczka gotowa: $Folder ($mb MB, $opisCommita, nexo z $sfera)"
