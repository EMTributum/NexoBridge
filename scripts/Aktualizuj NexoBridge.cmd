@echo off
rem Skrot na pulpit serwera EMT-SQL: pobiera najnowsze wydanie NexoBridge z EMT-APL-RDS i je wdraza.
rem Sam prosi o uprawnienia administratora. Szczegoly: scripts\aktualizuj-nexobridge.ps1 w repo NexoBridge.
setlocal
net session >nul 2>&1
if errorlevel 1 (
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

set "ZRODLO=\\EMT-APL-RDS\C$\Automatyzacja\Wydania\NexoBridge"
set "WYDANIE=C:\EMTApp_wydanie"

echo Pobieram wydanie z %ZRODLO% ...
robocopy "%ZRODLO%" "%WYDANIE%" /MIR /MT:16 /R:2 /W:2 /NP /NFL /NDL /NJH /NJS
if errorlevel 8 (
    echo.
    echo Nie udalo sie pobrac wydania. Sprawdz, czy EMT-APL-RDS dziala i czy wydanie zostalo zbudowane ^(scripts\wydaj.ps1^).
    pause
    exit /b 1
)

powershell -NoProfile -ExecutionPolicy Bypass -File "%WYDANIE%\aktualizuj-nexobridge.ps1" %*
echo.
pause
