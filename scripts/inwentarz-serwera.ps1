<#
  Spis plikow NexoBridge na serwerze (tylko odczyt - niczego nie zmienia).
  Uruchom na EMT-SQL w PowerShellu:
      powershell -ExecutionPolicy Bypass -File .\inwentarz-serwera.ps1
  Wynik: plik CSV na Pulpicie (inwentarz-emtapp-RRRRMMDD-GGMM.csv) - przeslij go do porownania.
#>
param(
    [string]$Root = 'C:\EMTApp',
    [string]$Out = (Join-Path ([Environment]::GetFolderPath('Desktop')) ("inwentarz-emtapp-{0}.csv" -f (Get-Date -Format 'yyyyMMdd-HHmm')))
)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path $Root)) { throw "Nie ma folderu $Root" }

# Logi i kopie zapasowe nie sa czescia programu - pomijamy.
$pomijane = '^(Logs|monitoring|archiwizacja)(\\|$)|_stare|_backup|\.bak$'
$rootFull = (Resolve-Path $Root).Path.TrimEnd('\')

$pliki = Get-ChildItem -Path $rootFull -Recurse -File -Force -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName.Substring($rootFull.Length + 1) -notmatch $pomijane }

$i = 0
$wynik = foreach ($f in $pliki) {
    $i++
    if ($i % 100 -eq 0) { Write-Progress -Activity 'Spis plikow' -Status "$i / $($pliki.Count)" -PercentComplete (100 * $i / $pliki.Count) }
    $hash = try { (Get-FileHash -Path $f.FullName -Algorithm SHA256).Hash } catch { 'BRAK_DOSTEPU' }
    [pscustomobject]@{
        Sciezka      = $f.FullName.Substring($rootFull.Length + 1)
        Rozmiar      = $f.Length
        Zmodyfikowany = $f.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss')
        Wersja       = $f.VersionInfo.FileVersion
        SHA256       = $hash
    }
}

$wynik | Sort-Object Sciezka | Export-Csv -Path $Out -NoTypeInformation -Encoding UTF8
Write-Host "Gotowe: $($wynik.Count) plikow -> $Out"
