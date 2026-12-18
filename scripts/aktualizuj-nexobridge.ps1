<#
  Aktualizacja NexoBridge (i archiwizatora) na serwerze EMT-SQL - uruchamiana skrotem "Aktualizuj NexoBridge"
  z pulpitu, ktory najpierw pobiera wydanie do C:\EMTApp_wydanie (tam lezy ten skrypt). Jako administrator.

  Przebieg:
   1. Porownuje wydanie z tym, co jest w C:\EMTApp (spis plikow) i pokazuje, co sie zmieni. Gdy nic - konczy.
   2. Pyta o potwierdzenie (T/N).
   3. Wstrzymuje most: nowe zlecenia dostaja "trwa aktualizacja, sprobuj za minute" (klasyfikator ponawia sam),
      a skrypt czeka, az skoncza sie trwajace zlecenia i zapytania (plus chwila na odebranie wynikow). Czeka tez,
      az skonczy sie archiwizacja, jesli wydanie zmienia archiwizator albo biblioteki nexo. Bez limitu czasu;
      wstrzymanie wygasa samo po 2 min, gdyby okno zostalo zamkniete.
   4. Zatrzymuje most (usluga NexoBridgeService albo zadanie Harmonogramu NexoBridgeBackground).
   5. Robi JEDNA kopie zapasowa (C:\EMTApp_poprzednia - poprzednia kopia jest usuwana): pliki programu, .env,
      a biblioteki nexo (NexoDLLs, ok. 1,2 GB) tylko wtedy, gdy wydanie je zmienia.
   6. Wgrywa nowa wersje, sprawdza kazdy plik ze spisem, pilnuje NEXO_BIN_PATH w .env.
   7. Uruchamia most i czeka, az odpowie juz nowa wersja. Gdy nie wstanie w 2 min - SAM WRACA do poprzedniej wersji.

  Zostaja nietkniete: .env (poza linia NEXO_BIN_PATH), employee-mappings.json, rcp-import-state.json,
  poczekalnia-baseline.json, Logs, monitoring, NexoBridgeBackup; w archiwizacji .env, s3.json, logs, temp.

  Recznie:  -TylkoSprawdz  pokazuje plan i niczego nie zmienia
            -Wycofaj       przywraca wersje z C:\EMTApp_poprzednia
            -Wymus         wdraza, nawet gdy pliki sie nie roznia
            -PrzejdzNaUsluge  jednorazowo: zamienia zadanie Harmonogramu NexoBridgeBackground na usluge Windows
                              NexoBridgeService (autostart, restart po awarii), z tym samym kontem co zadanie
#>
param(
    [string]$Cel = 'C:\EMTApp',
    [string]$Kopia = 'C:\EMTApp_poprzednia',
    [string]$AdresMostu = 'http://127.0.0.1:5000',
    [switch]$TylkoSprawdz,
    [switch]$Wycofaj,
    [switch]$Wymus,
    [switch]$PrzejdzNaUsluge,
    [switch]$BezPytania,
    [int]$SekundyOdbioruWynikow = 15,
    [int]$SekundyNaStart = 120,
    # Tylko do testow skryptu na makiecie: wlasne polecenia startu/zatrzymania zamiast uslugi/zadania.
    [scriptblock]$TestStart,
    [scriptblock]$TestStop
)

$ErrorActionPreference = 'Stop'
$Cel = [IO.Path]::GetFullPath($Cel).TrimEnd('\')
$Kopia = [IO.Path]::GetFullPath($Kopia).TrimEnd('\')
$wydanie = $PSScriptRoot
$wydanieMostu = Join-Path $wydanie 'most'
$wydanieArchiwizatora = Join-Path $wydanie 'archiwizacja'
$celArchiwizatora = Join-Path $Cel 'archiwizacja'
$nazwaUslugi = 'NexoBridgeService'
$nazwaZadania = 'NexoBridgeBackground'

$plikiSerwera = @('.env', 'employee-mappings.json', 'rcp-import-state.json', 'poczekalnia-baseline.json')
$folderyProgramu = @('NexoDLLs', 'Logistyka', 'Deklaracje', 'KontrolaSkarbowa', 'Schemas', 'runtimes', 'wwwroot',
    'cs', 'de', 'es', 'fr', 'it', 'ja', 'ko', 'pl', 'pt-BR', 'ru', 'tr', 'zh-Hans', 'zh-Hant')
$rozszerzeniaProgramu = @('.dll', '.exe', '.pdb', '.json', '.pak', '.chm', '.config', '.xml', '.txt', '.csv', '.ps1')
$plikiSerweraArchiwizatora = @('.env', 's3.json')
$folderySerweraArchiwizatora = @('logs', 'temp')
$tylkoWWydaniu = @('wdroz-paczke.ps1', 'inwentarz-serwera.ps1')

function Napisz([string]$tekst, [string]$kolor = 'Gray') { Write-Host $tekst -ForegroundColor $kolor }

# Pelna, dluga postac sciezki (C:\PROGRA~1 -> C:\Program Files) - procesy i .env potrafia podawac rozne zapisy.
Add-Type -Namespace Aktualizacja -Name Sciezki -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
public static extern uint GetLongPathName(string sciezka, System.Text.StringBuilder wynik, uint rozmiar);
'@
# Prawo "Logowanie w trybie uslugi" (SeServiceLogonRight) dla konta uslugi - services.msc nadaje je sam, New-Service nie.
Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
namespace Aktualizacja {
    public static class LsaPrawa {
        [StructLayout(LayoutKind.Sequential)] struct LSA_UNICODE_STRING { public ushort Length; public ushort MaximumLength; public IntPtr Buffer; }
        [StructLayout(LayoutKind.Sequential)] struct LSA_OBJECT_ATTRIBUTES { public int Length; public IntPtr RootDirectory; public IntPtr ObjectName; public uint Attributes; public IntPtr SecurityDescriptor; public IntPtr SecurityQualityOfService; }
        [DllImport("advapi32.dll")] static extern uint LsaOpenPolicy(IntPtr systemName, ref LSA_OBJECT_ATTRIBUTES attributes, uint access, out IntPtr policy);
        [DllImport("advapi32.dll")] static extern uint LsaAddAccountRights(IntPtr policy, byte[] sid, LSA_UNICODE_STRING[] rights, uint count);
        [DllImport("advapi32.dll")] static extern uint LsaClose(IntPtr policy);
        [DllImport("advapi32.dll")] static extern int LsaNtStatusToWinError(uint status);
        public static void Nadaj(string konto, string prawo) {
            var sid = (SecurityIdentifier)new NTAccount(konto).Translate(typeof(SecurityIdentifier));
            var bajty = new byte[sid.BinaryLength];
            sid.GetBinaryForm(bajty, 0);
            var atrybuty = new LSA_OBJECT_ATTRIBUTES();
            atrybuty.Length = Marshal.SizeOf(atrybuty);
            IntPtr polityka;
            uint status = LsaOpenPolicy(IntPtr.Zero, ref atrybuty, 0x00000810, out polityka);
            if (status != 0) throw new Win32Exception(LsaNtStatusToWinError(status));
            try {
                var tekst = new LSA_UNICODE_STRING();
                tekst.Buffer = Marshal.StringToHGlobalUni(prawo);
                tekst.Length = (ushort)(prawo.Length * 2);
                tekst.MaximumLength = (ushort)(tekst.Length + 2);
                try {
                    status = LsaAddAccountRights(polityka, bajty, new[] { tekst }, 1);
                    if (status != 0) throw new Win32Exception(LsaNtStatusToWinError(status));
                } finally { Marshal.FreeHGlobal(tekst.Buffer); }
            } finally { LsaClose(polityka); }
        }
    }
}
'@

# Konto z zadania Harmonogramu bywa podane bez domeny/komputera ("Administrator") - usluga potrzebuje pelnej nazwy.
function Pelne-Konto([string]$konto) {
    if ($konto -match '[\\@]') { return $konto }
    try { return ([Security.Principal.NTAccount]$konto).Translate([Security.Principal.SecurityIdentifier]).Translate([Security.Principal.NTAccount]).Value }
    catch { return ".\$konto" }
}

function Pelna-Sciezka([string]$sciezka) {
    if (-not $sciezka) { return '' }
    $pelna = [IO.Path]::GetFullPath($sciezka.Trim().Trim('"', "'")).TrimEnd('\')
    $bufor = New-Object System.Text.StringBuilder 1024
    if ([Aktualizacja.Sciezki]::GetLongPathName($pelna, $bufor, 1024) -gt 0) { $pelna = $bufor.ToString().TrimEnd('\') }
    return $pelna
}
function Przerwij([string]$tekst) { Napisz "`nPRZERWANO: $tekst" Red; exit 1 }

# ---------- spisy plikow ----------

function Wczytaj-Spis([string]$plik, [switch]$WymagajSum) {
    $spis = @{}
    if (Test-Path -LiteralPath $plik) {
        foreach ($w in Import-Csv -LiteralPath $plik) {
            if ($WymagajSum -and ($w.SHA256 -notmatch '^[0-9A-Fa-f]{64}$' -or [string]::IsNullOrWhiteSpace($w.Sciezka))) {
                throw "Niepoprawna suma SHA-256 w $plik dla '$($w.Sciezka)'. Zbuduj wydanie ponownie."
            }
            $spis[$w.Sciezka] = $w.SHA256
        }
        if ($WymagajSum -and $spis.Count -eq 0) { throw "Pusty spis w $plik. Zbuduj wydanie ponownie." }
    }
    return $spis
}

# Hash plikow w $folder dla sciezek ze spisu; brakujacy plik = $null.
function Zmierz([string]$folder, [hashtable]$spis) {
    $wynik = @{}
    foreach ($sciezka in $spis.Keys) {
        $plik = Join-Path $folder $sciezka
        $wynik[$sciezka] = if (Test-Path -LiteralPath $plik) { (Get-FileHash -LiteralPath $plik -Algorithm SHA256).Hash } else { $null }
    }
    return $wynik
}

function Roznice([hashtable]$nowy, [hashtable]$obecny) {
    @($nowy.Keys | Where-Object { $nowy[$_] -ne $obecny[$_] } | Sort-Object)
}

# ---------- .env ----------

function Odczytaj-Env([string]$plikEnv, [string]$klucz) {
    if (-not (Test-Path $plikEnv)) { return $null }
    $linia = Get-Content $plikEnv | Where-Object { $_ -match "^\s*$klucz\s*=" } | Select-Object -First 1
    if (-not $linia) { return $null }
    return ($linia -replace "^\s*$klucz\s*=\s*", '').Trim().Trim('"', "'")
}

# Zmienia tylko linie NEXO_BIN_PATH (albo ja dopisuje). Latin1 mapuje bajty 1:1 - reszta pliku bajt w bajt bez zmian.
function Ustaw-BinPath([string]$plikEnv, [string]$wartosc) {
    $latin1 = [Text.Encoding]::GetEncoding(28591)
    $tekst = $latin1.GetString([IO.File]::ReadAllBytes($plikEnv))
    $wzor = [regex]'(?m)^[ \t]*NEXO_BIN_PATH[ \t]*=[^\r\n]*'
    $linia = "NEXO_BIN_PATH=$wartosc"
    if ($wzor.IsMatch($tekst)) { $tekst = $wzor.Replace($tekst, $linia.Replace('$', '$$')) }
    else {
        $nl = if ($tekst.Contains("`r`n")) { "`r`n" } else { "`n" }
        if ($tekst.Length -gt 0 -and -not $tekst.EndsWith("`n")) { $tekst += $nl }
        $tekst += $linia + $nl
    }
    [IO.File]::WriteAllBytes($plikEnv, $latin1.GetBytes($tekst))
}

# ---------- most: stan, wstrzymanie, start/stop ----------

$naglowki = @{}
$klucz = Odczytaj-Env (Join-Path $Cel '.env') 'NEXO_BRIDGE_API_KEY'
if ($klucz) { $naglowki['X-Nexo-Bridge-Api-Key'] = $klucz }

function Zapytaj-Most([string]$metoda, [string]$sciezka) {
    try { return Invoke-RestMethod -Method $metoda -Uri "$AdresMostu$sciezka" -Headers $naglowki -TimeoutSec 10 -UseBasicParsing }
    catch { return $null }
}

function Most-Odpowiada { [bool](Zapytaj-Most 'GET' '/ping') }

function Procesy-Mostu {
    $folder = (Pelna-Sciezka $Cel) + '\'
    @(Get-Process -Name 'NexoBridge' -ErrorAction SilentlyContinue | Where-Object { -not $_.Path -or (Pelna-Sciezka $_.Path).StartsWith($folder, [StringComparison]::OrdinalIgnoreCase) })
}

function Usluga-Mostu { Get-Service -Name $nazwaUslugi -ErrorAction SilentlyContinue }
function Zadanie-Mostu { try { Get-ScheduledTask -TaskName $nazwaZadania -ErrorAction Stop } catch { $null } }

function Opis-Uruchamiania {
    if ($TestStart) { return 'polecenie testowe' }
    $u = Usluga-Mostu
    if ($u) { return "usluga $nazwaUslugi ($($u.Status))" }
    $z = Zadanie-Mostu
    if ($z) { return "zadanie Harmonogramu $nazwaZadania ($($z.State))" }
    return 'nie znaleziono uslugi ani zadania - most trzeba uruchomic recznie'
}

function Zatrzymaj-Most {
    if ($TestStop) { & $TestStop }
    else {
        $u = Usluga-Mostu
        if ($u) {
            if ($u.Status -ne 'Stopped') { Stop-Service -Name $nazwaUslugi -Force; $u.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60)) }
        }
        elseif (Zadanie-Mostu) {
            Disable-ScheduledTask -TaskName $nazwaZadania | Out-Null
            Stop-ScheduledTask -TaskName $nazwaZadania
        }
    }
    $koniec = (Get-Date).AddSeconds(60)
    while ((Procesy-Mostu).Count -gt 0 -and (Get-Date) -lt $koniec) { Start-Sleep -Seconds 1 }
    # Most jest juz bez pracy (wstrzymany i bezczynny) - pozostale procesy pomocnicze mozna zamknac.
    Procesy-Mostu | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
    if ((Procesy-Mostu).Count -gt 0) { throw "NexoBridge.exe z $Cel nadal dziala - nie moge podmienic plikow." }
    # Drugie zabezpieczenie: port mostu nie moze juz odpowiadac (np. most uruchomiony z innego folderu).
    if (Most-Odpowiada) { throw "po zatrzymaniu most nadal odpowiada na $AdresMostu - nie wiem, co to za proces; nie podmieniam plikow." }
}

function Uruchom-Most {
    if ($TestStart) { & $TestStart; return $true }
    $u = Usluga-Mostu
    if ($u) { Start-Service -Name $nazwaUslugi; return $true }
    if (Zadanie-Mostu) {
        Enable-ScheduledTask -TaskName $nazwaZadania | Out-Null
        Start-ScheduledTask -TaskName $nazwaZadania
        return $true
    }
    return $false
}

# Czeka, az most odpowie, i (gdy znamy commit) az odpowie juz nowa wersja.
function Czekaj-NaMost([string]$commit) {
    $koniec = (Get-Date).AddSeconds($SekundyNaStart)
    while ((Get-Date) -lt $koniec) {
        Start-Sleep -Seconds 2
        $stan = Zapytaj-Most 'GET' '/api/aktualizacja/stan'
        if ($stan -and (-not $commit -or $stan.commit -eq $commit)) { return $true }
        if (-not $stan -and -not $commit -and (Most-Odpowiada)) { return $true }
    }
    return $false
}

function Commit-Z([string]$plik, [string]$wzor) {
    if (-not (Test-Path $plik)) { return $null }
    $linia = Get-Content $plik | Where-Object { $_ -match $wzor } | Select-Object -First 1
    if ($linia -match "$wzor\s*([0-9a-f]{7,40})") { return $Matches[1] }
    return $null
}

# ---------- kopia i przywracanie ----------

function Elementy-Programu([string]$folder, [bool]$zNexoDlls) {
    @(Get-ChildItem -LiteralPath $folder -Force | Where-Object {
        if ($plikiSerwera -contains $_.Name) { return $false }
        if ($_.PSIsContainer) { return ($folderyProgramu -contains $_.Name) -and ($zNexoDlls -or $_.Name -ne 'NexoDLLs') }
        return $rozszerzeniaProgramu -contains $_.Extension.ToLower()
    })
}

function Elementy-Archiwizatora([string]$folder) {
    if (-not (Test-Path $folder)) { return @() }
    @(Get-ChildItem -LiteralPath $folder -Force | Where-Object {
        if ($_.PSIsContainer) { return $folderySerweraArchiwizatora -notcontains $_.Name }
        return $plikiSerweraArchiwizatora -notcontains $_.Name
    })
}

function Przywroc-Z-Kopii {
    if (-not (Test-Path $Kopia)) { throw "Nie ma kopii $Kopia - nie ma do czego wracac." }
    $zNexoDlls = Test-Path (Join-Path $Kopia 'NexoDLLs')
    Elementy-Programu $Cel $zNexoDlls | Remove-Item -Recurse -Force
    Get-ChildItem -LiteralPath $Kopia -Force | Where-Object { $_.Name -notin @('.env', 'archiwizacja', 'KOPIA.txt') } |
        ForEach-Object { Move-Item -LiteralPath $_.FullName -Destination $Cel }
    if (Test-Path (Join-Path $Kopia '.env')) { Copy-Item (Join-Path $Kopia '.env') (Join-Path $Cel '.env') -Force }
    $kopiaArchiwizatora = Join-Path $Kopia 'archiwizacja'
    if (Test-Path $kopiaArchiwizatora) {
        Elementy-Archiwizatora $celArchiwizatora | Remove-Item -Recurse -Force
        Get-ChildItem -LiteralPath $kopiaArchiwizatora -Force | ForEach-Object { Move-Item -LiteralPath $_.FullName -Destination $celArchiwizatora }
    }
    Remove-Item $Kopia -Recurse -Force
}

# Wstrzymuje most i czeka (bez limitu) na koniec trwajacej pracy i - gdy trzeba - archiwizacji. Stary most bez
# /api/aktualizacja: pyta, czy mimo to kontynuowac.
function Wstrzymaj-I-Czekaj([bool]$czekajNaArchiwizacje) {
    $wstrzymany = $false
    if (Most-Odpowiada) {
        $stan = Zapytaj-Most 'POST' '/api/aktualizacja/wstrzymaj'
        if ($stan) { $wstrzymany = $true }
        else {
            # Pierwsze przejscie: na serwerze dziala jeszcze most bez /api/aktualizacja (albo zly klucz w .env).
            Napisz "`nObecny most nie umie wstrzymac pracy (starsza wersja albo zly klucz API w .env)." Yellow
            Napisz 'Upewnij sie, ze klasyfikator nic teraz nie zleca (np. backfill, faktury) - zatrzymanie przerwie trwajace zlecenia.' Yellow
            if (-not $BezPytania -and (Read-Host 'Mimo to kontynuowac teraz? [T/N]') -notmatch '^[TtYy]') { Napisz 'Niczego nie zmieniono.'; exit 0 }
        }
    }
    if ($wstrzymany) {
        Napisz "`nMost wstrzymany - nowe zlecenia czekaja. Czekam na koniec trwajacej pracy..."
        $ostatnieOdnowienie = Get-Date
        $ostatniOpis = ''
        while ($true) {
            if (((Get-Date) - $ostatnieOdnowienie).TotalSeconds -ge 30) { Zapytaj-Most 'POST' '/api/aktualizacja/wstrzymaj' | Out-Null; $ostatnieOdnowienie = Get-Date }
            $stan = Zapytaj-Most 'GET' '/api/aktualizacja/stan'
            if (-not $stan) { Napisz '   most nie odpowiada - zakladam, ze nic nie trwa.' Yellow; break }
            $archiwizacja = $czekajNaArchiwizacje -and @(Get-Process -Name 'NexoAchiwizacja' -ErrorAction SilentlyContinue).Count -gt 0
            if ($stan.bezczynny -and $stan.bezczynnyOdSekund -ge $SekundyOdbioruWynikow -and -not $archiwizacja) { break }
            $opis = if (-not $stan.bezczynny) {
                $kolejki = @($stan.kolejki | ForEach-Object { "$($_.nazwa)$(if ($_.wTrakcie) { ' (w trakcie)' })$(if ($_.czeka -gt 0) { " +$($_.czeka) w kolejce" })" })
                "trwa: " + ((@($kolejki) + @($(if ($stan.zapytania -gt 0) { "zapytania: $($stan.zapytania)" })) + @($(if ($stan.sesjeSfery -gt 0) { "sesje Sfery: $($stan.sesjeSfery)" }))) -join ', ')
            } elseif ($archiwizacja) { 'trwa archiwizacja (NexoAchiwizacja.exe)' } else { 'koniec pracy - chwila na odebranie wynikow przez klasyfikator' }
            if ($opis -ne $ostatniOpis) { Napisz "   $(Get-Date -Format 'HH:mm:ss') $opis"; $ostatniOpis = $opis }
            Start-Sleep -Seconds 2
        }
    }
    if ($czekajNaArchiwizacje -and @(Get-Process -Name 'NexoAchiwizacja' -ErrorAction SilentlyContinue).Count -gt 0) {
        Napisz '   Czekam na koniec archiwizacji (NexoAchiwizacja.exe) - wydanie zmienia jej pliki albo biblioteki nexo...'
        while (@(Get-Process -Name 'NexoAchiwizacja' -ErrorAction SilentlyContinue).Count -gt 0) {
            if ($wstrzymany) { Zapytaj-Most 'POST' '/api/aktualizacja/wstrzymaj' | Out-Null }
            Start-Sleep -Seconds 10
        }
    }
}

# ---------- tryb -Wycofaj ----------

if ($Wycofaj) {
    if (-not (Test-Path $Kopia)) { Przerwij "nie ma kopii $Kopia." }
    Napisz "Przywracam poprzednia wersje z $Kopia (opis kopii: $(if (Test-Path (Join-Path $Kopia 'KOPIA.txt')) { (Get-Content (Join-Path $Kopia 'KOPIA.txt')) -join ' ' } else { 'brak' }))."
    if (-not $BezPytania -and (Read-Host 'Przywrocic? [T/N]') -notmatch '^[TtYy]') { Napisz 'Niczego nie zmieniono.'; exit 0 }
    Wstrzymaj-I-Czekaj $false
    Zatrzymaj-Most
    Przywroc-Z-Kopii
    if (-not (Uruchom-Most)) { Napisz 'Przywrocono pliki - uruchom most recznie.' Yellow; exit 0 }
    if (Czekaj-NaMost $null) { Napisz 'Gotowe: przywrocono poprzednia wersje i most odpowiada.' Green }
    else { Napisz "Przywrocono poprzednia wersje, ale most nie odpowiada - sprawdz log w $Cel\Logs." Red; exit 1 }
    exit 0
}

# ---------- tryb -PrzejdzNaUsluge ----------

if ($PrzejdzNaUsluge) {
    if (Usluga-Mostu) { Napisz "Usluga $nazwaUslugi juz istnieje ($((Usluga-Mostu).Status)) - nic do zrobienia." Green; exit 0 }
    $zadanie = Zadanie-Mostu
    if (-not $zadanie) { Przerwij "nie ma zadania Harmonogramu $nazwaZadania - nie wiem, na jakim koncie uruchamiac most." }
    # Dokladne konto z definicji zadania (tam bywa SID, a Principal.UserId podaje sama nazwe bez domeny/komputera).
    $konto = "$($zadanie.Principal.UserId)".Trim()
    try {
        $idZadania = "$(([xml](Export-ScheduledTask -TaskName $nazwaZadania)).Task.Principals.Principal.UserId)".Trim()
        if ($idZadania -match '^S-1-') { $konto = ([Security.Principal.SecurityIdentifier]$idZadania).Translate([Security.Principal.NTAccount]).Value }
        elseif ($idZadania) { $konto = $idZadania }
    } catch { }
    $systemowe = (-not $konto) -or $konto -match '^(SYSTEM|NT AUTHORITY\\SYSTEM|LocalSystem|S-1-5-18)$'
    if (-not $systemowe) { $konto = Pelne-Konto $konto }
    Napisz "Zadanie $nazwaZadania uruchamia most na koncie: $(if ($systemowe) { 'SYSTEM' } else { $konto })"
    Napisz "Usluga $nazwaUslugi dostanie to samo konto, autostart i ponowne uruchomienie po awarii (po 1 min, 1 min, 5 min)."
    $dane = $null
    if (-not $systemowe) {
        Napisz "Podaj haslo konta $konto (usluga loguje sie tym kontem; haslo trafia tylko do Windows)."
        $dane = Get-Credential -UserName $konto -Message "Haslo konta $konto dla uslugi NexoBridge"
        if (-not $dane) { Napisz 'Niczego nie zmieniono.'; exit 0 }
        # Nazwa poprawiona w oknie (np. EMT\Administrator zamiast EMT-SQL\Administrator) tez musi byc pelna.
        $konto = Pelne-Konto $dane.UserName
        $dane = New-Object System.Management.Automation.PSCredential($konto, $dane.Password)
        # Haslo i prawo do logowania jako usluga sprawdzamy, ZANIM most zostanie zatrzymany.
        try {
            Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\cmd.exe') -ArgumentList '/c', 'exit' -Credential $dane `
                -WorkingDirectory $env:SystemRoot -WindowStyle Hidden -Wait -ErrorAction Stop
        }
        catch { Przerwij "Windows nie przyjal hasla konta $konto ($($_.Exception.Message)). Most dziala jak dotad." }
        try {
            [Aktualizacja.LsaPrawa]::Nadaj($konto, 'SeServiceLogonRight')
            Napisz "Konto $konto ma prawo 'Logowanie w trybie uslugi'."
        }
        catch { Przerwij "nie udalo sie nadac kontu $konto prawa 'Logowanie w trybie uslugi' ($($_.Exception.Message)). Most dziala jak dotad." }
    }
    if (-not $BezPytania -and (Read-Host 'Przejsc teraz na usluge? Most zostanie na chwile zatrzymany. [T/N]') -notmatch '^[TtYy]') { Napisz 'Niczego nie zmieniono.'; exit 0 }
    Wstrzymaj-I-Czekaj $false
    Zatrzymaj-Most
    $parametry = @{ Name = $nazwaUslugi; BinaryPathName = "`"$(Join-Path $Cel 'NexoBridge.exe')`""; DisplayName = 'NexoBridge';
        Description = 'Most klasyfikatora faktur do nexo (Sfera). Aktualizacja: skrot Aktualizuj NexoBridge na pulpicie.'; StartupType = 'Automatic' }
    if ($dane) { $parametry.Credential = $dane }
    try {
        New-Service @parametry | Out-Null
        & sc.exe failure $nazwaUslugi reset= 86400 actions= restart/60000/restart/60000/restart/300000 | Out-Null
        Start-Service -Name $nazwaUslugi
        if (-not (Czekaj-NaMost $null)) { throw 'usluga wystartowala, ale most nie odpowiada' }
        Napisz "`nGotowe: most dziala jako usluga $nazwaUslugi. Zadanie Harmonogramu $nazwaZadania jest wylaczone (mozesz je pozniej usunac)." Green
        exit 0
    }
    catch {
        $blad = $_.Exception.Message
        Napisz "`nNie udalo sie uruchomic uslugi: $blad" Red
        if (Usluga-Mostu) { Stop-Service -Name $nazwaUslugi -Force -ErrorAction SilentlyContinue; & sc.exe delete $nazwaUslugi | Out-Null }
        Enable-ScheduledTask -TaskName $nazwaZadania | Out-Null
        Start-ScheduledTask -TaskName $nazwaZadania
        Napisz "Wrocilem do zadania Harmonogramu - most $(if (Czekaj-NaMost $null) { 'dziala jak dotad' } else { 'NIE odpowiada, sprawdz C:\EMTApp\Logs' })." Yellow
        if ($blad -match '1069|logowan|logon') { Napisz 'Najczestsza przyczyna: konto nie ma prawa "Logowanie w trybie uslugi". Zaloz usluge recznie w services.msc - tam Windows nada je sam.' Yellow }
        exit 1
    }
}

# ---------- plan ----------

if (-not (Test-Path (Join-Path $wydanieMostu 'spis-paczki.csv'))) { Przerwij "w $wydanie nie ma wydania (most\spis-paczki.csv) - zbuduj je na EMT-APL-RDS: scripts\wydaj.ps1." }
if (-not (Test-Path (Join-Path $Cel 'NexoBridge.exe'))) { Przerwij "w $Cel nie ma NexoBridge.exe." }
if (-not (Test-Path (Join-Path $Cel '.env'))) { Przerwij "w $Cel nie ma pliku .env." }

Napisz "Wydanie:"
Get-Content (Join-Path $wydanie 'WYDANIE.txt') -ErrorAction SilentlyContinue | ForEach-Object { Napisz "   $_" }
$commitNowy = Commit-Z (Join-Path $wydanieMostu 'WERSJA.txt') 'Commit:'
$commitObecny = Commit-Z (Join-Path $Cel 'WERSJA.txt') 'Commit:'
Napisz "Obecnie w $Cel`: most $(if ($commitObecny) { "commit $commitObecny" } else { '(wersja nieznana)' })"

try {
    $spisMostu = Wczytaj-Spis (Join-Path $wydanieMostu 'spis-paczki.csv') -WymagajSum
    $spisArchiwizatora = Wczytaj-Spis (Join-Path $wydanie 'spis-archiwizacji.csv') -WymagajSum
}
catch { Przerwij $_.Exception.Message }
foreach ($p in $tylkoWWydaniu) { $spisMostu.Remove($p) }
Napisz 'Porownuje pliki (przy pierwszym uruchomieniu liczy sumy kontrolne bibliotek nexo - do minuty)...'
$spisObecny = Wczytaj-Spis (Join-Path $Cel 'spis-paczki.csv')
$obecny = if ($spisObecny.Count -gt 0) { $spisObecny } else { Zmierz $Cel $spisMostu }
# Spis z poprzedniego wdrozenia mowi, co bylo wgrane; pliki spoza niego mierzymy na dysku.
foreach ($s in @($spisMostu.Keys | Where-Object { -not $obecny.ContainsKey($_) })) { $obecny[$s] = (Zmierz $Cel @{ $s = '' })[$s] }
$zmianyMostu = Roznice $spisMostu $obecny
$zmienioneNexoDlls = @($zmianyMostu | Where-Object { $_ -like 'NexoDLLs\*' })
$nadmiaroweNexoDlls = @()
if (Test-Path (Join-Path $Cel 'NexoDLLs')) {
    $celNexo = (Resolve-Path (Join-Path $Cel 'NexoDLLs')).Path.TrimEnd('\')
    $nadmiaroweNexoDlls = @(Get-ChildItem -LiteralPath $celNexo -Recurse -File -Force |
        ForEach-Object { 'NexoDLLs\' + $_.FullName.Substring($celNexo.Length + 1) } | Where-Object { -not $spisMostu.ContainsKey($_) })
}
$wymianaNexoDlls = ($zmienioneNexoDlls.Count + $nadmiaroweNexoDlls.Count) -gt 0

$zmianyArchiwizatora = @()
if ($spisArchiwizatora.Count -gt 0 -and (Test-Path $celArchiwizatora)) {
    $zmianyArchiwizatora = Roznice $spisArchiwizatora (Zmierz $celArchiwizatora $spisArchiwizatora)
}

$binPath = Odczytaj-Env (Join-Path $Cel '.env') 'NEXO_BIN_PATH'
$oczekiwanyBinPath = Join-Path $Cel 'NexoDLLs'
$binPathOk = $binPath -and ((Pelna-Sciezka $binPath) -ieq (Pelna-Sciezka $oczekiwanyBinPath))

Napisz "Most: zmienionych plikow $($zmianyMostu.Count) (biblioteki nexo: $(if ($wymianaNexoDlls) { "TAK - $($zmienioneNexoDlls.Count) zmienionych, $($nadmiaroweNexoDlls.Count) do usuniecia" } else { 'bez zmian' }))"
$zmianyMostu | Where-Object { $_ -notlike 'NexoDLLs\*' } | Select-Object -First 15 | ForEach-Object { Napisz "   $_" }
Napisz "Archiwizator: $(if (-not (Test-Path $celArchiwizatora)) { "brak $celArchiwizatora - pomijam" } elseif ($zmianyArchiwizatora.Count -gt 0) { "zmienionych plikow $($zmianyArchiwizatora.Count)" } else { 'bez zmian' })"
Napisz "Uruchamianie mostu: $(Opis-Uruchamiania)"
Napisz "Most teraz: $(if (Most-Odpowiada) { 'dziala' } else { 'nie odpowiada' })"
if (-not $binPathOk) { Napisz "NEXO_BIN_PATH w .env: $binPath - zostanie ustawione $oczekiwanyBinPath" Yellow }
Napisz "Kopia zapasowa: $Kopia ($(if ($wymianaNexoDlls) { 'program + biblioteki nexo' } else { 'tylko program, bez bibliotek nexo' }))$(if (Test-Path $Kopia) { ' - obecna kopia zostanie zastapiona' })"
$stareKopie = @(Get-ChildItem (Split-Path $Cel -Parent) -Directory -Filter ((Split-Path $Cel -Leaf) + '_kopia_*') -ErrorAction SilentlyContinue)
if ($stareKopie.Count -gt 0) { Napisz "Stare kopie z dawnego skryptu (mozesz je usunac recznie): $(($stareKopie | ForEach-Object Name) -join ', ')" Yellow }

$nicDoZrobienia = $zmianyMostu.Count -eq 0 -and $zmianyArchiwizatora.Count -eq 0 -and -not $nadmiaroweNexoDlls -and $binPathOk
if ($nicDoZrobienia -and -not $Wymus) { Napisz "`nWszystko jest aktualne - niczego nie zmieniam." Green; exit 0 }
if ($TylkoSprawdz) { Napisz "`nTryb -TylkoSprawdz: niczego nie zmieniono."; exit 0 }
if (-not $BezPytania -and (Read-Host "`nWdrozyc? [T/N]") -notmatch '^[TtYy]') { Napisz 'Niczego nie zmieniono.'; exit 0 }

$logFolder = Join-Path $Cel 'Logs'
if (-not (Test-Path $logFolder)) { New-Item -ItemType Directory $logFolder | Out-Null }
try { Start-Transcript -Path (Join-Path $logFolder ("aktualizacja-{0}.log" -f (Get-Date -Format 'yyyyMMdd-HHmmss'))) | Out-Null } catch { }

# ---------- wstrzymanie i czekanie na koniec pracy ----------

# Etap decyduje, co zrobic po bledzie: 'praca' - nic nie zmieniono (wznow most), 'zatrzymany' - most stoi, pliki
# jeszcze nietkniete (uruchom go), 'pliki' - kopia/wgrywanie trwa albo skonczone (wroc do poprzedniej wersji).
$etap = 'praca'
$czekajNaArchiwizacje = $wymianaNexoDlls -or $zmianyArchiwizatora.Count -gt 0
try {
    Wstrzymaj-I-Czekaj $czekajNaArchiwizacje

    # ---------- zatrzymanie, kopia, wgranie ----------

    Napisz 'Zatrzymuje most...'
    Zatrzymaj-Most
    $etap = 'zatrzymany'

    if (Test-Path $Kopia) { Remove-Item $Kopia -Recurse -Force }
    $etap = 'pliki'
    New-Item -ItemType Directory $Kopia | Out-Null
    "Kopia z $(Get-Date -Format 'yyyy-MM-dd HH:mm'), most commit $commitObecny" | Set-Content (Join-Path $Kopia 'KOPIA.txt')
    Copy-Item (Join-Path $Cel '.env') $Kopia
    Elementy-Programu $Cel $wymianaNexoDlls | ForEach-Object { Move-Item -LiteralPath $_.FullName -Destination $Kopia }
    if ($zmianyArchiwizatora.Count -gt 0) {
        New-Item -ItemType Directory (Join-Path $Kopia 'archiwizacja') | Out-Null
        Elementy-Archiwizatora $celArchiwizatora | ForEach-Object { Move-Item -LiteralPath $_.FullName -Destination (Join-Path $Kopia 'archiwizacja') }
    }
    Napisz "Kopia zapasowa: $Kopia"

    $pomin = @('/XF') + $tylkoWWydaniu
    if (-not $wymianaNexoDlls) { $pomin += @('/XD', (Join-Path $wydanieMostu 'NexoDLLs')) }
    robocopy $wydanieMostu $Cel /E /MT:16 /R:2 /W:2 /NP /NFL /NDL /NJH /NJS @pomin | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "kopiowanie mostu nie powiodlo sie (robocopy $LASTEXITCODE)" }
    if ($zmianyArchiwizatora.Count -gt 0) {
        robocopy $wydanieArchiwizatora $celArchiwizatora /E /R:2 /W:2 /NP /NFL /NDL /NJH /NJS | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "kopiowanie archiwizatora nie powiodlo sie (robocopy $LASTEXITCODE)" }
    }
    if (-not $binPathOk) { Ustaw-BinPath (Join-Path $Cel '.env') $oczekiwanyBinPath }

    $doSprawdzenia = @{}
    foreach ($s in $spisMostu.Keys) { if ($wymianaNexoDlls -or $s -notlike 'NexoDLLs\*') { $doSprawdzenia[$s] = $spisMostu[$s] } }
    $niezgodne = @(Roznice $doSprawdzenia (Zmierz $Cel $doSprawdzenia))
    if ($zmianyArchiwizatora.Count -gt 0) { $niezgodne += @(Roznice $spisArchiwizatora (Zmierz $celArchiwizatora $spisArchiwizatora) | ForEach-Object { "archiwizacja\$_" }) }
    $binPo = Odczytaj-Env (Join-Path $Cel '.env') 'NEXO_BIN_PATH'
    if (-not ($binPo -and (Pelna-Sciezka $binPo) -ieq (Pelna-Sciezka $oczekiwanyBinPath))) { $niezgodne += "NEXO_BIN_PATH w .env = '$binPo'" }
    if ($niezgodne.Count -gt 0) { throw ("po skopiowaniu nie zgadza sie: " + (($niezgodne | Select-Object -First 10) -join ', ')) }
    Napisz "Wgrano i sprawdzono: most $($doSprawdzenia.Count) plikow$(if ($zmianyArchiwizatora.Count -gt 0) { ", archiwizator $($spisArchiwizatora.Count) plikow" })."

    # ---------- start ----------

    Napisz 'Uruchamiam most...'
    if (-not (Uruchom-Most)) { Napisz 'Nie znalazlem uslugi ani zadania - uruchom most recznie.' Yellow; exit 0 }
    if (Czekaj-NaMost $commitNowy) {
        $etap = 'gotowe'
        Napisz "`nGotowe: most dziala w nowej wersji$(if ($commitNowy) { " (commit $commitNowy)" }). Poprzednia wersja jest w $Kopia." Green
        exit 0
    }
    throw "most nie odpowiedzial w nowej wersji w ciagu $SekundyNaStart s"
}
catch {
    $blad = $_.Exception.Message
    if ($etap -eq 'praca') {
        if (Most-Odpowiada) { Zapytaj-Most 'POST' '/api/aktualizacja/wznow' | Out-Null }
        Przerwij "$blad - most nie byl zatrzymany, dziala jak dotad."
    }
    if ($etap -eq 'zatrzymany') {
        $uruchomiony = (Uruchom-Most) -and (Czekaj-NaMost $null)
        Przerwij "$blad - pliki nie zostaly zmienione; most $(if ($uruchomiony) { 'uruchomiony ponownie w dotychczasowej wersji' } else { 'NIE odpowiada - uruchom go recznie' })."
    }
    Napisz "`nBLAD: $blad" Red
    Napisz 'Wracam do poprzedniej wersji...' Yellow
    try {
        Zatrzymaj-Most
        Przywroc-Z-Kopii
        if ((Uruchom-Most) -and (Czekaj-NaMost $null)) { Napisz 'Przywrocono poprzednia wersje - most dziala jak przed aktualizacja.' Yellow }
        else { Napisz "Przywrocono pliki poprzedniej wersji, ale most nie odpowiada - uruchom go recznie i sprawdz $Cel\Logs." Red }
    }
    catch { Napisz "Powrot sie nie udal: $($_.Exception.Message). Pliki poprzedniej wersji sa w $Kopia." Red }
    exit 1
}
finally {
    try { Stop-Transcript | Out-Null } catch { }
}
