<#
  Wdrozenie paczki NexoBridge na serwerze. Paczka = zawartosc bin\Release po "dotnet build -c Release"
  (skrypt laduje tam sam). Skopiuj caly folder na serwer (nie do C:\EMTApp) i uruchom w nim, jako administrator:

      powershell -ExecutionPolicy Bypass -File .\wdroz-paczke.ps1 -TylkoSprawdz   # nic nie zmienia, pokazuje plan
      powershell -ExecutionPolicy Bypass -File .\wdroz-paczke.ps1                 # wdrozenie

  Co robi:
   1. zatrzymuje usluge NexoBridge,
   2. PRZENOSI dotychczasowy program (pliki programu i foldery NexoDLLs, Logistyka, Deklaracje, KontrolaSkarbowa,
      Schemas, foldery jezykowe) do kopii C:\EMTApp_kopia_RRRRMMDD-GGMM - nic nie jest kasowane,
   3. kopiuje paczke, sprawdza kazdy plik ze spisem paczki,
   4. uruchamia usluge i czeka, az most zacznie nasluchiwac.
  Zostaja na miejscu: .env, employee-mappings.json, rcp-import-state.json, poczekalnia-baseline.json, Logs
  i wszystko, czego skrypt nie rozpoznaje jako czesci programu (wypisuje to).

  Powrot do poprzedniej wersji: zatrzymaj usluge, przenies zawartosc kopii z powrotem do C:\EMTApp, uruchom usluge.
#>
param(
    [string]$Cel = 'C:\EMTApp',
    [switch]$TylkoSprawdz,
    [int]$Port = 5000
)

$ErrorActionPreference = 'Stop'
$paczka = $PSScriptRoot
$spisPaczki = Join-Path $paczka 'spis-paczki.csv'
if (-not (Test-Path $spisPaczki)) { throw "W folderze $paczka nie ma spis-paczki.csv - to nie jest paczka z budowania Release (bin\Release)." }
if (-not (Test-Path (Join-Path $Cel 'NexoBridge.exe'))) { throw "W $Cel nie ma NexoBridge.exe - sprawdz parametr -Cel." }

$zostaw = @('.env', 'employee-mappings.json', 'rcp-import-state.json', 'poczekalnia-baseline.json')
$folderyProgramu = @('NexoDLLs', 'Logistyka', 'Deklaracje', 'KontrolaSkarbowa', 'Schemas', 'runtimes', 'wwwroot',
    'cs', 'de', 'es', 'fr', 'it', 'ja', 'ko', 'pl', 'pt-BR', 'ru', 'tr', 'zh-Hans', 'zh-Hant')
$rozszerzeniaProgramu = @('.dll', '.exe', '.pdb', '.json', '.pak', '.chm', '.config', '.xml', '.txt', '.csv', '.ps1')
$skryptyPaczki = @('wdroz-paczke.ps1', 'inwentarz-serwera.ps1', 'spis-paczki.csv')

# --- plan
$doPrzeniesienia = @()
$pozostawione = @()
foreach ($e in Get-ChildItem -Path $Cel -Force) {
    if ($zostaw -contains $e.Name) { $pozostawione += "$($e.Name) (plik serwera)"; continue }
    if ($e.PSIsContainer) {
        if ($folderyProgramu -contains $e.Name) { $doPrzeniesienia += $e } else { $pozostawione += "$($e.Name)\ (nieznany folder)" }
    }
    elseif ($rozszerzeniaProgramu -contains $e.Extension.ToLower()) { $doPrzeniesienia += $e }
    else { $pozostawione += "$($e.Name) (nieznany plik)" }
}

# Sfera pracuje w folderze NEXO_BIN_PATH (pliki .pak, wzory). Paczka trzyma biblioteki nexo tylko w NexoDLLs,
# wiec .env serwera musi wskazywac ten folder - inaczej po wdrozeniu Sfera szukalaby ich w miejscu, gdzie juz ich nie ma.
$binPath = (Get-Content (Join-Path $Cel '.env') -ErrorAction SilentlyContinue |
    Where-Object { $_ -match '^\s*NEXO_BIN_PATH\s*=' } | Select-Object -First 1) -replace '^\s*NEXO_BIN_PATH\s*=\s*', '' -replace '["'']', ''
$oczekiwanyBinPath = Join-Path $Cel 'NexoDLLs'
$binPathOk = $binPath -and ($binPath.Trim().TrimEnd('\') -ieq $oczekiwanyBinPath)

$usluga = Get-CimInstance Win32_Service | Where-Object { $_.PathName -match [regex]::Escape((Join-Path $Cel 'NexoBridge.exe')) } | Select-Object -First 1
$kopia = "{0}_kopia_{1}" -f $Cel.TrimEnd('\'), (Get-Date -Format 'yyyyMMdd-HHmm')

Write-Host "Paczka:  $paczka"
if (Test-Path (Join-Path $paczka 'WERSJA.txt')) { Get-Content (Join-Path $paczka 'WERSJA.txt') | ForEach-Object { Write-Host "         $_" } }
Write-Host "Cel:     $Cel"
Write-Host "Usluga:  $(if ($usluga) { "$($usluga.Name) ($($usluga.State))" } else { 'nie znaleziono uslugi z tym NexoBridge.exe' })"
Write-Host "Kopia:   $kopia"
Write-Host "NEXO_BIN_PATH w .env: $(if ($binPath) { $binPath } else { '(brak)' }) $(if ($binPathOk) { '- OK' } else { "- POWINNO BYC $oczekiwanyBinPath" })"
Write-Host "Do kopii trafi: $($doPrzeniesienia.Count) pozycji (pliki programu: $(@($doPrzeniesienia | Where-Object { -not $_.PSIsContainer }).Count), foldery: $((@($doPrzeniesienia | Where-Object { $_.PSIsContainer }) | ForEach-Object Name) -join ', '))"
Write-Host "Zostaje na miejscu:"
$pozostawione | ForEach-Object { Write-Host "   $_" }

if ($TylkoSprawdz) { Write-Host "`nTryb -TylkoSprawdz: niczego nie zmieniono."; return }
if (-not $binPathOk) { throw "Popraw w $Cel\.env linie NEXO_BIN_PATH=$oczekiwanyBinPath i uruchom skrypt ponownie - niczego nie zmieniono." }

# --- 1. zatrzymanie
if ($usluga) {
    if ($usluga.State -ne 'Stopped') {
        Write-Host "`nZatrzymuje usluge $($usluga.Name)..."
        Stop-Service -Name $usluga.Name -Force
        (Get-Service -Name $usluga.Name).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
    }
}
$proces = Get-Process -Name 'NexoBridge' -ErrorAction SilentlyContinue | Where-Object { $_.Path -like (Join-Path $Cel '*') }
if ($proces) { throw "NexoBridge.exe z $Cel nadal dziala (PID $($proces.Id -join ', ')). Zatrzymaj go i uruchom skrypt ponownie - niczego nie przeniesiono." }

# --- 2. przeniesienie starego programu do kopii
New-Item -ItemType Directory -Path $kopia | Out-Null
foreach ($e in $doPrzeniesienia) { Move-Item -Path $e.FullName -Destination $kopia }
Write-Host "Stary program przeniesiony do $kopia"

# --- 3. kopiowanie paczki i kontrola
Get-ChildItem -Path $paczka -Force | Where-Object { $skryptyPaczki -notcontains $_.Name } | ForEach-Object {
    Copy-Item -Path $_.FullName -Destination $Cel -Recurse -Force
}
$niezgodne = @()
foreach ($w in Import-Csv $spisPaczki) {
    $plik = Join-Path $Cel $w.Sciezka
    if (-not (Test-Path $plik)) { $niezgodne += "brak $($w.Sciezka)"; continue }
    if ((Get-FileHash $plik -Algorithm SHA256).Hash -ne $w.SHA256) { $niezgodne += "inny plik $($w.Sciezka)" }
}
foreach ($z in $zostaw) {
    if (-not (Test-Path (Join-Path $Cel $z)) -and (Test-Path (Join-Path $kopia $z))) { $niezgodne += "brak pliku serwera $z" }
}
if ($niezgodne.Count -gt 0) {
    Write-Warning ("Po skopiowaniu cos sie nie zgadza (usluga NIE zostala uruchomiona):`n - " + (($niezgodne | Select-Object -First 30) -join "`n - "))
    Write-Warning "Powrot: przenies zawartosc $kopia z powrotem do $Cel i uruchom usluge."
    exit 1
}
Write-Host "Skopiowano i sprawdzono $(@(Import-Csv $spisPaczki).Count) plikow - wszystkie zgodne ze spisem paczki."

# --- 4. uruchomienie
if (-not $usluga) { Write-Host "`nNie znalazlem uslugi - uruchom NexoBridge tak jak zwykle."; return }
Write-Host "Uruchamiam usluge $($usluga.Name)..."
Start-Service -Name $usluga.Name
$koniec = (Get-Date).AddSeconds(90)
$slucha = $false
while ((Get-Date) -lt $koniec -and -not $slucha) {
    Start-Sleep -Seconds 3
    $slucha = [bool](Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue)
}
if ($slucha) { Write-Host "Gotowe: NexoBridge dziala i nasluchuje na porcie $Port." }
else { Write-Warning "Usluga uruchomiona, ale po 90 s nikt nie nasluchuje na porcie $Port - sprawdz log w C:\EMTApp\Logs." }
