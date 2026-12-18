<#
  Spis plikow NexoBridge na serwerze (tylko odczyt - niczego nie zmienia).
  Uruchom na EMT-SQL w PowerShellu:
      powershell -ExecutionPolicy Bypass -File .\inwentarz-serwera.ps1
  Wynik: plik CSV na Pulpicie (inwentarz-emtapp-RRRRMMDD-GGMM.csv) - przeslij go do porownania.
#>
param(
    [string]$Root = 'C:\EMTApp',
    [string]$Out = (Join-Path ([Environment]::GetFolderPath('Desktop')) ("inwentarz-emtapp-{0}.csv" -f (Get-Date -Format 'yyyyMMdd-HHmm'))),
    [switch]$WymagajSum
)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path $Root)) { throw "Nie ma folderu $Root" }

# Logi i kopie zapasowe nie sa czescia programu - pomijamy.
$pomijane = '^(Logs|monitoring|archiwizacja)(\\|$)|_stare|_backup|\.bak$'
$rootFull = (Resolve-Path $Root).Path.TrimEnd('\')

$bladListowania = if ($WymagajSum) { 'Stop' } else { 'SilentlyContinue' }
$pliki = @(Get-ChildItem -LiteralPath $rootFull -Recurse -File -Force -ErrorAction $bladListowania |
    Where-Object { $_.FullName.Substring($rootFull.Length + 1) -notmatch $pomijane })
if ($WymagajSum -and $pliki.Count -eq 0) { throw "Nie ma plikow do zapisania w spisie $rootFull." }

$i = 0
# Wywolanie z MSBuild nie musi miec dostepnego polecenia Get-FileHash.
$sha256 = [Security.Cryptography.SHA256]::Create()
try {
    $wynik = @(foreach ($f in $pliki) {
        $i++
        if ($i % 100 -eq 0) { Write-Progress -Activity 'Spis plikow' -Status "$i / $($pliki.Count)" -PercentComplete (100 * $i / $pliki.Count) }
        try {
            $strumien = [IO.File]::OpenRead($f.FullName)
            try { $hash = [BitConverter]::ToString($sha256.ComputeHash($strumien)).Replace('-', '') }
            finally { $strumien.Dispose() }
        }
        catch {
            if ($WymagajSum) { throw "Nie udalo sie obliczyc SHA-256 dla $($f.FullName): $($_.Exception.Message)" }
            $hash = 'BRAK_DOSTEPU'
        }
        [pscustomobject]@{
            Sciezka      = $f.FullName.Substring($rootFull.Length + 1)
            Rozmiar      = $f.Length
            Zmodyfikowany = $f.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss')
            Wersja       = $f.VersionInfo.FileVersion
            SHA256       = $hash
        }
    })
}
finally { $sha256.Dispose() }

$wynik | Sort-Object Sciezka | Export-Csv -LiteralPath $Out -NoTypeInformation -Encoding UTF8
Write-Host "Gotowe: $($wynik.Count) plikow -> $Out"
