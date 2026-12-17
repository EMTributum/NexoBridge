# NexoBridge

Usługa Windows (ASP.NET Core 8, minimal API) będąca mostem między aplikacją **KlasyfikatorFaktur** (Python) a programami
**InsERT nexo**. Przyjmuje zlecenia po HTTP, loguje się do baz nexo przez **Sferę** (SDK InsERT-u) albo czyta je
bezpośrednio SQL-em i zwraca wyniki. Nie ma własnej bazy danych – stan zleceń trzyma w pamięci.

Więcej: [docs/ARCHITEKTURA.md](docs/ARCHITEKTURA.md) (struktura, wzorzec zleceń, pełna lista endpointów),
[docs/RcpImportPlan.md](docs/RcpImportPlan.md) (import RCP).

## 1. Rola w systemie

- **Kto woła:** wyłącznie backend KlasyfikatorFaktur – klienci HTTP w `src/services/nexo_*_client.py` (adres z
  `NEXO_BRIDGE_URL`) oraz `src/workers/nexo_bridge_listener.py`, który słucha postępu na hubie SignalR `/progressHub`.
- **Czego dotyka:**
  - **baza biura** (`Nexo_EMTRIBUTUM SP. Z O.O.`) – Subiekt (cennik klientów, wystawianie FS klientom biura,
    wysyłka do KSeF i mailem, maile kadr), moduł Biuro (lista klientów, flagi VAT, opiekunowie), raporty SQL;
  - **bazy klientów** (`Nexo_<nazwa>`) – Rachmistrz (import faktur z EPP, VAT, podgląd podatków, ZUS właściciela),
    Rewizor (import faktur, uzupełnianie numerów KSeF w zapisach), Gratyfikant (listy płac, deklaracje ZUS/PIT,
    import czasu pracy RCP, odczyty kadrowe).
- **Jak:** zlecenia zapisujące i ciężkie idą przez kolejkę i Sferę (odpowiedź `202 {jobId}`, wynik przez
  `GET .../{jobId}` lub SignalR); proste odczyty idą synchronicznie SQL-em na koncie tylko do odczytu, bez Sfery.

### Słowniczek

| Pojęcie | Znaczenie |
|---|---|
| **nexo** | Rodzina programów InsERT-u; każda firma ma własną bazę SQL Server `Nexo_...`. |
| **Sfera** | Dodatek/SDK nexo do sterowania programami z kodu (`InsERT.Moria.Sfera.dll`). Sesja = logowanie operatora nexo do jednej bazy jako jeden produkt (`ProductId`); zajmuje licencję do `Dispose()`. |
| **Subiekt** | Sprzedaż. Tu: faktury biura dla klientów (FS), cennik, KSeF, maile. |
| **Rachmistrz** | Księga przychodów i rozchodów / ryczałt. Domyślny produkt w `SferaEngine`. |
| **Rewizor** | Pełna księgowość (dekrety, np. dokument DK). |
| **Gratyfikant** | Kadry i płace (listy płac, rachunki, potrącenia komornicze, e-ZLA). |
| **Biuro** | Moduł biura rachunkowego w nexo (klienci biura, opiekunowie). |
| **KSeF** | Krajowy System e-Faktur. Most generuje e-fakturę w Subiekcie i przekazuje ją do wysyłki. |
| **FS** | Faktura sprzedaży. |
| **EPP** | Plik wymiany danych InsERT-u (Scanye eksportuje w nim faktury do importu). |
| **Poczekalnia** | Dokumenty czekające w nexo na zaksięgowanie. |
| **RCP** | Ewidencja czasu pracy – import do Gratyfikanta. |
| **KZM** | Kontrola zamknięcia miesiąca (odczyt stanu deklaracji klientów). |
| **WARSZTATOWNIA** | Baza testowa `Nexo_CIERACHOWSKA DOROTA-WARSZTATOWNIA` – jedyna, na której wolno swobodnie zapisywać. |
| **Usługi_Programistyczne** | Testowa baza Rewizora (wg ustaleń zespołu; nazwa nie występuje w kodzie – pełną nazwę potwierdź u opiekuna projektu). |

## 2. Wymagania i budowanie

- **Tylko Windows x64:** `net8.0-windows10.0.17763.0`, `PlatformTarget=x64`, `RuntimeIdentifier=win-x64`, włączone
  WPF i WinForms (wymaga ich Sfera). Do budowania: .NET SDK 8 lub nowszy.
- Paczka **nie jest self-contained** – na serwerze muszą być runtime'y .NET 8: `Microsoft.NETCore.App`,
  `Microsoft.AspNetCore.App`, `Microsoft.WindowsDesktop.App`.
- **Biblioteki nexo** (`NexoBridge/NexoDLLs/`, ok. 790 plików, ~1,1 GB, w `.gitignore`) – nie ma ich w repo:
  - kompilacja odwołuje się do nich ścieżkami `NexoDLLs\*.dll` (ok. 580 jawnych referencji w `NexoBridge.csproj`);
  - źródło: folder `Bin` nexo SDK (Sfera) od InsERT-u **w tej samej wersji co nexo w biurze**. Najprościej
    skopiować `C:\EMTApp\NexoDLLs` z serwera. Po aktualizacji nexo w biurze trzeba podmienić cały folder i
    przetestować (patrz pułapki: refleksja);
  - folder musi zawierać też podfoldery `Deklaracje`, `KontrolaSkarbowa`, `Logistyka` (zipy schematów – bez
    `Logistyka\SchemyEFaktur.zip` nie powstanie e-faktura), `Schemas` (`Sledz.xsd` – bez niego naliczanie list płac
    nie działa; build ostrzega o braku) i pliki `.pak`.
- **nexo SDK (opcjonalne):** folder SDK z podfolderami `Bin` i `Narzedzia` wskazuje zmienna środowiskowa
  `NEXO_SDK_DIR` albo `dotnet build -p:NexoSdkDir=...`. Używa go tylko krok `PostBuild`: kopiuje `Xml.pak`,
  `ijwhost.dll`, `Microsoft.Data.SqlClient.SNI.dll` z SDK (bez SDK – z `NexoDLLs`) i buduje pakiet nexo narzędziem
  `PackageAndInstallerBuilder.exe` (bez SDK – pomija). Brak SDK nie blokuje budowania.
- **Co build robi z bibliotekami:** referencje nexo lądują w `bin\<konf>\NexoDLLs\`, cały `NexoDLLs` jest kopiowany
  do wyjścia, zipy schematów obok exe (`Deklaracje\`, `KontrolaSkarbowa\`, `Logistyka\`), `Sledz.xsd` do `Schemas\`.
  W działaniu `Program.RegisterNexoRuntimeResolvers()` dopisuje `NexoDLLs` (z podfolderami) do `PATH` i rejestruje
  resolvery bibliotek zarządzanych i natywnych, które szukają w `NexoDLLs`.
- **Debug vs Release:**
  - `Debug` – kopiuje do `bin\Debug` lokalne `.env`, `employee-mappings.json`, `rcp-import-state.json`.
  - `Release` (`dotnet build NexoBridge\NexoBridge.csproj -c Release`, domyślny `bin\Release`) – najpierw **kasuje
    `bin\Release`**, buduje, na końcu uruchamia `scripts\przygotuj-paczke.ps1`, który robi z folderu paczkę
    wdrożeniową (sekcja 7). Błąd skryptu = błąd budowania. Plików serwera (`.env`, pliki `.json` z danymi) w paczce
    nie ma. Budowanie z innym folderem (`-o`) niczego nie czyści i nie robi paczki.

## 3. Uruchomienie lokalne

1. Umieść biblioteki w `NexoBridge\NexoDLLs\` (sekcja 2).
2. Skopiuj `NexoBridge\.env.example` do `NexoBridge\.env` i uzupełnij. Program czyta `.env` z folderu exe
   (`AppContext.BaseDirectory`), a gdy go tam nie ma – z bieżącego katalogu (DotNetEnv). `NEXO_BIN_PATH` ustaw na
   `<repo>\NexoBridge\bin\Debug\NexoDLLs` – `SferaEngine` robi z tego folderu katalog roboczy procesu; bez zmiennej
   sesja Sfery się nie uruchomi.
3. `dotnet run --project NexoBridge` (albo F5 w Visual Studio). Adres jest wpisany w kod: **`http://0.0.0.0:5000`**
   (porty z `launchSettings.json` są pomijane).
4. Sprawdzenie: `GET http://localhost:5000/ping` → `{"status":"Online"}` (bez klucza).
5. **Autoryzacja:** nagłówek `X-Nexo-Bridge-Api-Key` z wartością `NEXO_BRIDGE_API_KEY`. Gdy zmienna jest pusta, most
   **nie wymaga klucza** (ostrzeżenie w logu), ale e-ZLA i zapisy kadrowe (listy płac, rozliczenia właścicieli,
   deklaracje) zwracają wtedy 503.
6. Login i hasło operatora nexo **nie są w `.env`** – przychodzą w treści każdego zlecenia Sfery
   (`username`/`password`). Konto SQL Sfery i raportów to `DB_USER`; odczyty kadrowe, KZM i sprawozdań wymagają
   osobnego konta tylko do odczytu `DB_READ_USER` (most odmawia, gdy to konto ma rolę sysadmin).
7. Logi: `bin\Debug\Logs\nexobridge-RRRRMMDD.log` (14 dni) i `nexobridge-attachments-debug-*.log`.

### Zasady pracy ze Sferą i bazami

- **Każdą zmianę lub test dotykający Sfery najpierw sprawdzamy w NexoBridgeKonsola** (`C:\Automatyzacja\NexoBridgeKonsola`,
  osobny projekt poza tym repo). To poligon – wolno w nim dodawać flagi diagnostyczne i prototypy. Do NexoBridge
  przenosimy dopiero kod sprawdzony w Konsoli; w NexoBridge nie dodajemy trybów diagnostycznych.
- Odczyty – na dowolnej bazie. Zapisy – **tylko na WARSZTATOWNI**. Usuwanie danych albo zapis na innej bazie – tylko
  po zgodzie. Nowa ścieżka, której „tylko odczyt” nie jest potwierdzony (np. `Wylicz`/`Nalicz` w Sferze), idzie
  najpierw na WARSZTATOWNIĘ z porównaniem `@@DBTS` przed i po.

## 4. Struktura (skrót)

`Program.cs` (start, tryby procesów potomnych, resolvery bibliotek, rejestracja usług) · `API/` (endpointy, plik na
obszar) · `Services/` (logika, kolejki `*JobQueue`, magazyny wyników `*ResultStore`, odczyty SQL `*SqlService`) ·
`Workers/` (`BackgroundService` – jeden na typ zlecenia) · `Models/` (DTO zleceń i raportów) · `Infrastructure/`
(`SferaEngine`, `SferaSessionGate`, postęp, porównanie klucza API) · `Hubs/ProgressHub.cs` (SignalR).
19 typów zleceń korzysta z jednego wzorca: kolejka + magazyn wyników + worker + endpointy POST/GET. Część zleceń
uruchamia **osobny proces** `NexoBridge.exe --<tryb>` na każdego klienta. Szczegóły: [docs/ARCHITEKTURA.md](docs/ARCHITEKTURA.md).

## 5. Najważniejsze endpointy

Pełna, pogrupowana lista (ok. 70 tras): [docs/ARCHITEKTURA.md](docs/ARCHITEKTURA.md#5-endpointy).

| Metoda i ścieżka | Do czego |
|---|---|
| `GET /ping` | Healthcheck (bez klucza API). |
| `GET /api/aktualizacja/stan`, `POST .../wstrzymaj`, `POST .../wznow` | Bezpieczna aktualizacja: czy most pracuje, wstrzymanie nowych zleceń (503 + `Retry-After`) i wznowienie. Tylko z samego serwera (127.0.0.1). |
| `POST /api/jobs/import` | Import faktur EPP (+PDF, numery KSeF) do Rachmistrza/Rewizora klienta, opcjonalnie VAT/VAT-UE. Postęp i wynik przez SignalR. |
| `POST /api/jobs/invoices`, `GET .../{jobId}` | Wystawienie FS w Subiekcie biura (automat rozliczeń). Powtórzony `idempotencyKey` → 409 `DUPLICATE`. |
| `POST /api/jobs/invoice-delivery`, `GET .../{jobId}` | Doręczenie faktur: wysyłka do KSeF i/lub mail z PDF. |
| `POST /api/jobs/billing-snapshot`, `/api/jobs/billing-clients` | Odczyt cennika klienta / listy klientów do rozliczenia (Subiekt biura). |
| `POST /api/office-reports/sales-invoices` | FS z pozycjami wystawione w miesiącu (SQL, baza biura). |
| `POST /api/kadry/listy-plac/nalicz` | Naliczenie list płac firmy (zapis, proces potomny, wymaga klucza API). |
| `GET /api/logs/nexo-bridge?before=&windowSeconds=` | Fragment logu mostu (dla Klasyfikatora). |

## 6. Ważne zasady i pułapki

- **Jedna sesja Sfery naraz w procesie.** `SferaSessionGate` to statyczny semafor (1). Każde miejsce, które w procesie
  głównym otwiera `SferaEngine`, musi trzymać bramkę od `Uruchom()` do końca pracy na sesji. To **tylko konwencja** –
  nic tego nie wymusza. Powód: Sfera ma statyczny stan i przy dwóch sesjach naraz sypie się losowo („Brak zalogowanego
  operatora”, błąd WPF `TouchScreenMode`). Długie zlecenie blokuje więc pozostałe.
- **Procesy potomne.** Zlecenia „po klientach” (liczniki kadrowe, ZUS właściciela, podgląd podatków, backfill, zapisy
  kadrowe) uruchamiają `NexoBridge.exe --<tryb>`: wejście JSON na stdin (z hasłem operatora), wynik JSON na stdout
  między znacznikami `###..._START###`/`###..._END###` (Sfera potrafi dopisać coś na stdout). Gałęzie trybów muszą
  stać **na początku `Main`**, przed użyciem typów `InsERT.*` – JIT rozwiązuje referencje przy wejściu do metody,
  zanim resolver `NexoDLLs` zdąży się zarejestrować.
- **Wszystko w pamięci.** Kolejki (`Channel`), wyniki, klucze idempotencji faktur, blokady 409 „ta sama firma i
  miesiąc” – **restart usługi je kasuje**. Zlecenia w kolejce przepadają, `GET` zwraca 404, a ponowione po restarcie
  wystawienie faktury nie zostanie przez most rozpoznane jako duplikat.
- **Wątki STA.** Doręczenie faktur (KSeF + wydruk PDF przez WPF/Stimulsoft) i maile kadr pracują na osobnym wątku STA,
  tak jak w Konsoli z `[STAThread]`. Nie przenoś tej pracy na zwykły wątek puli.
- **Efekty uboczne `SferaEngine.Uruchom`:** zmienia katalog roboczy całego procesu na `NEXO_BIN_PATH` i dopisuje go do
  `PATH`; statyczny konstruktor tworzy `System.Windows.Application`.
- **Refleksja i `dynamic`.** Wiele miejsc szuka interfejsów Sfery po nazwie (`SferaInterfaceTypeCache`,
  `SferaReflectionHelpers`) albo używa `dynamic` (VAT, PIT, KSeF, załączniki). Kod się kompiluje, a błąd wychodzi
  dopiero w działaniu – zwłaszcza po aktualizacji nexo. Każdą nową wersję `NexoDLLs` sprawdź na WARSZTATOWNI.
- **Kompletność `NexoDLLs`.** Brak pojedynczej biblioteki nie psuje startu, tylko konkretną funkcję. 15.12.2026 na
  serwerze brakowało bibliotek i nie działała wysyłka do KSeF. Dlatego `przygotuj-paczke.ps1` porównuje liczbę plików
  `NexoDLLs` z repo i sprawdza listę wymaganych plików (m.in. `InsERT.WebServices.Client.KSeF2.CollectiveIdentifiers.dll`).
  Biblioteki `InsERT.*.dll` mają leżeć w `NexoDLLs`, nie obok exe – z wyjątkiem 7 bibliotek, których szuka obok exe
  wydruk faktury do maila (Stimulsoft kompiluje wzorzec z odwołaniami do plików w folderze programu; bez nich
  „Could not find file 'C:\EMTApp\InsERT.Moria.PolaWlasne.dll'”). `przygotuj-paczke.ps1` kopiuje je przy każdym
  budowaniu z `NexoDLLs`, więc wersja zawsze się zgadza; lista jest w skrypcie.
- **Limit czasu importu:** zlecenie `/api/jobs/import` dłuższe niż `NEXO_IMPORT_JOB_TIMEOUT_MINUTES` (120) dostaje
  FAILED, ale wywołania Sfery nie da się przerwać – bramka zostaje zajęta. `NEXO_IMPORT_JOB_TIMEOUT_EXIT=true` kończy
  wtedy proces kodem 1 (ma sens tylko z ustawionym w usłudze Windows ponownym uruchomieniem po awarii).
- **Bezpieczeństwo:** zwykły HTTP, a w treści zleceń jest hasło operatora nexo – most ma być dostępny tylko w sieci
  wewnętrznej. Na produkcji `NEXO_BRIDGE_API_KEY` musi być ustawiony (tę samą wartość ma Klasyfikator).

## 7. Wdrożenie

Serwer `EMT-SQL`, program w `C:\EMTApp`, logi w `C:\EMTApp\Logs`. Most uruchamia usługa Windows `NexoBridgeService`
(do 2026-12 było to zadanie Harmonogramu `NexoBridgeBackground` – patrz „Przejście na usługę” niżej). Archiwizator
(`C:\EMTApp\archiwizacja`, repo `NexoAchiwizacja`) korzysta z tych samych bibliotek nexo (`C:\EMTApp\NexoDLLs`),
więc wydaje się go zawsze razem z mostem.

**1. Wydanie – na EMT-APL-RDS** (tu jest repo i biblioteki nexo, których nie ma w git):
```
powershell -ExecutionPolicy Bypass -File C:\Automatyzacja\NexoBridge\scripts\wydaj.ps1
```
- Pilnuje aktualnego kodu: w repo mostu i archiwizatora robi `git fetch`, odmawia przy niezapisanych zmianach albo
  niewypchniętych commitach, a gdy repo jest za `origin` – robi `git pull --ff-only`. Buduje się tylko z `main`/`master`.
- Puszcza testy mostu, buduje most (`dotnet build -c Release` → `bin\Release`, sprawdzenie kompletu przez
  `scripts\przygotuj-paczke.ps1`: wymagane pliki, liczba plików `NexoDLLs`, brak plików serwera i `InsERT.*.dll` obok
  exe, `WERSJA.txt`, `spis-paczki.csv` z SHA256) i archiwizator (`dotnet publish`).
- Składa jedno wydanie w `C:\Automatyzacja\Wydania\NexoBridge` (`most\`, `archiwizacja\` + `spis-archiwizacji.csv`,
  `aktualizuj-nexobridge.ps1`, `Aktualizuj NexoBridge.cmd`, `WYDANIE.txt`). Powstaje obok i podmienia stare na końcu.

**2. Aktualizacja – na EMT-SQL:** dwuklik w skrót **„Aktualizuj NexoBridge”** na pulpicie (plik
`scripts\Aktualizuj NexoBridge.cmd`, raz skopiowany na pulpit). Sam prosi o uprawnienia administratora, pobiera wydanie
robocopy z `\EMT-APL-RDS\C$\Automatyzacja\Wydania\NexoBridge` do `C:\EMTApp_wydanie` i uruchamia
`aktualizuj-nexobridge.ps1`, który:
1. porównuje wydanie z `C:\EMTApp` (spis z poprzedniego wdrożenia, przy pierwszym – sumy kontrolne plików) i pokazuje,
   co się zmieni; gdy nic – kończy,
2. pyta o potwierdzenie,
3. **wstrzymuje most** (`POST /api/aktualizacja/wstrzymaj`): nowe zlecenia (POST/PUT/DELETE pod `/api`) dostają 503
   z `Retry-After: 60` i `X-NexoBridge-Aktualizacja: 1` – Klasyfikator ponawia je sam po minucie; odczyty (GET) działają,
   żeby dało się dokończyć odpytywanie trwających zleceń. Skrypt czeka bez limitu, aż `GET /api/aktualizacja/stan`
   pokaże brak pracy (zlecenia w kolejkach, zapytania, sesje Sfery – `Infrastructure\PracaMostu.cs`) przez 15 s
   (czas na odebranie wyników), a gdy wydanie zmienia archiwizator albo biblioteki nexo – też na koniec archiwizacji.
   Wstrzymanie wygasa samo po 2 min bez odnowienia (zamknięte okno nie zostawi mostu zablokowanego),
4. zatrzymuje most (usługę, a dawniej zadanie Harmonogramu) i sprawdza, że proces nie żyje i port nie odpowiada,
5. robi **jedną** kopię zapasową w `C:\EMTApp_poprzednia` (poprzednia jest usuwana): pliki programu i `.env`, a
   `NexoDLLs` (~1,2 GB) tylko wtedy, gdy wydanie je zmienia; archiwizator – gdy się zmienia (bez `.env`, `s3.json`,
   `logs`, `temp`),
6. wgrywa wydanie, sprawdza SHA256 każdego pliku ze spisem i `NEXO_BIN_PATH=C:\EMTApp\NexoDLLs` w `.env` (zmienia tylko
   tę linię),
7. uruchamia most i do 2 min czeka, aż `/api/aktualizacja/stan` odpowie commitem z wydania; inaczej **sam wraca** do
   wersji z kopii.

Zostają nietknięte: `.env` (poza `NEXO_BIN_PATH`), `employee-mappings.json`, `rcp-import-state.json`,
`poczekalnia-baseline.json`, `Logs`, `monitoring`, `NexoBridgeBackup`. Przebieg zapisuje się w
`C:\EMTApp\Logs\aktualizacja-*.log`.

Ręcznie (PowerShell jako administrator, w `C:\EMTApp_wydanie`): `-TylkoSprawdz` (plan, nic nie zmienia), `-Wycofaj`
(powrót do `C:\EMTApp_poprzednia`), `-Wymus` (wdrożenie mimo braku różnic). Przy pierwszym przejściu na skrypt na
serwerze działa jeszcze most bez `/api/aktualizacja` – skrypt mówi, że nie umie go wstrzymać, i pyta, czy kontynuować
(wtedy trzeba trafić na moment, gdy Klasyfikator nic nie zleca).

**Przejście na usługę (jednorazowo):** w `C:\EMTApp_wydanie`, PowerShell jako administrator:
`powershell -ExecutionPolicy Bypass -File .\aktualizuj-nexobridge.ps1 -PrzejdzNaUsluge`. Skrypt odczytuje konto
zadania `NexoBridgeBackground` (dla zwykłego konta prosi o jego hasło), wstrzymuje most i czeka na koniec pracy,
zakłada usługę `NexoBridgeService` na tym samym koncie (autostart, restart po awarii po 1/1/5 min), wyłącza zadanie
i sprawdza, że most odpowiada. Gdy usługa nie wstanie, usuwa ją i wraca do zadania. Program używa
`AppContext.BaseDirectory` (`.env`, `Logs`, `NexoDLLs`), więc katalog roboczy usługi (System32) mu nie przeszkadza.

**Spis serwera:** `scripts\inwentarz-serwera.ps1` (tylko odczyt) – CSV z plikami `C:\EMTApp` (rozmiar, wersja,
SHA256) na Pulpicie, do porównania z paczką.

## 8. Testy

- `NexoBridge.Tests` – xUnit, **tylko czysta logika** (bez Sfery i bez bazy): liczniki list płac, doręczenie faktur,
  kadry (deklaracje, listy płac, maile, e-ZLA, obecność, szczegóły firmy, rozliczenia właścicieli), KZM,
  sprawozdania, bezpiecznik sprawdzania VAT, import.
- Projekt **nie jest w `NexoBridge.sln`** – `dotnet build NexoBridge.sln` go pomija. Uruchomienie z katalogu repo:
  `dotnet test NexoBridge.Tests`.
- Wymaga `NexoBridge\NexoDLLs` – testy budują projekt główny w Debug i dociągają biblioteki nexo z
  `NexoBridge\bin\Debug\NexoDLLs` (`ModuleInit.cs`).
- Brak CI (`.github/workflows` jest pusty) i testów integracyjnych ze Sferą – te robimy ręcznie w Konsoli na
  WARSZTATOWNI.

## 9. Znane słabe miejsca

- Stan tylko w pamięci (kolejki, wyniki, idempotencja, blokady 409) – restart gubi zlecenia w toku.
- Część magazynów wyników (billing, faktury, liczniki kadrowe, ZUS właściciela, podgląd podatków, flagi VAT, RCP,
  duplikaty) nigdy nie usuwa raportów – pamięć rośnie do restartu. Wygasanie mają tylko backfill, doręczenie i maile
  kadr (24 h) oraz zapisy kadrowe (6 h).
- Jedna sesja Sfery naraz – kolejki różnych obszarów czekają na siebie; bramka pilnowana tylko konwencją.
- Klucz API w kodzie opcjonalny; HTTP bez szyfrowania z hasłami nexo w treści.
- `NexoBridge.csproj`: ok. 580 ręcznie wypisanych referencji
  do `NexoDLLs` – aktualizacja nexo wymaga ręcznej pracy.
- `Program.cs` ma ok. 1270 linii (wszystkie tryby procesów potomnych w jednym pliku).
- Refleksja/`dynamic` na obiektach Sfery – błędy wychodzą dopiero w działaniu; testy nie obejmują Sfery.
- Pozostałości dawnych etapów: `NexoBridge/faktury/Faktura.epp` (kod go już nie używa), `NexoBridge/GEMINI.md`
  (nieaktualny opis), `test_ksef_epp.py` i przykładowy `.epp` w katalogu głównym.
