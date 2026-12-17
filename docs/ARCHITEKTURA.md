# NexoBridge – architektura i endpointy

Uzupełnienie [README](../README.md). Ścieżki plików względem `NexoBridge/`.

## 1. Katalogi

| Miejsce | Co tam jest |
|---|---|
| `Program.cs` | `Main`: najpierw gałęzie trybów procesów potomnych, potem `.env` (DotNetEnv), resolvery `NexoDLLs`, Serilog (`<exe>\Logs`), Kestrel na `http://0.0.0.0:5000`, usługa Windows (`AddWindowsService`, nazwa `NexoBridgeService`), CORS (`ALLOWED_ORIGIN`), middleware klucza API, rejestracja kolejek/magazynów/workerów i `Map*Endpoints()`. Na końcu metody `Run*Worker()` trybów potomnych. |
| `API/` | Statyczne klasy `*Endpoints` z metodą rozszerzającą `Map*Endpoints(this IEndpointRouteBuilder)`. Walidacja wejścia, wrzucenie do kolejki albo synchroniczne wywołanie serwisu SQL. |
| `Services/` | Logika domenowa i dostęp do danych: `*JobQueue` (kolejki), `*ResultStore` / `*JobStore` (wyniki w pamięci), `*Service` (praca na sesji Sfery), `*SqlService` / `*Sql` (odczyty SQL bez Sfery), `*Logic` / `*Extractor` / `*Counter` (czysta logika, testowana w `NexoBridge.Tests`). |
| `Workers/` | `BackgroundService` na każdy typ zlecenia: pętla „weź z kolejki → wykonaj → zapisz wynik”. `RcpPollingBackgroundWorker` sam planuje import RCP (dni 1–10 miesiąca, 06:00 i 18:00, za poprzedni miesiąc; tylko gdy ustawione `RCP_SOURCE_URL` i dane logowania). |
| `Models/` | DTO zleceń (`*Job`), raportów (`*Report`/`*Result`) i kontraktów procesów potomnych (`*WorkerModels`). |
| `Infrastructure/` | `SferaEngine` (logowanie do Sfery), `SferaSessionGate` (jedna sesja naraz), `SferaInterfaceTypeCache`, `ProgressTracker`/`JobProgressPlan` (postęp), `ApiKeyComparer`, `ChildProcessLogging`, kontekst okresu obrachunkowego. |
| `Hubs/ProgressHub.cs` | Hub SignalR `/progressHub`. Klient woła `SubscribeToJob(jobId)` i dostaje zdarzenia grupy `jobId`: `ReceiveProgress(procent, wiadomosc, jobId)` oraz raport końcowy (`ReceiveTaxReport`, `ReceiveInvoiceCreationReport`, `ReceiveBillingSnapshotReport`, `ReceivePayrollCountsReport` itd.). |
| `NexoDLLs/` | Biblioteki i zasoby nexo (poza gitem). |
| Pliki danych obok exe | `employee-mappings.json` (mapowanie pracowników RCP → PESEL), `rcp-import-state.json` (stan importu RCP), `poczekalnia-baseline.json` (znane dokumenty poczekalni). Most sam je zmienia; poza gitem i poza paczką wdrożeniową. |

## 2. Wzorzec zlecenia (kolejka + magazyn + worker + endpointy)

Na przykładzie wystawiania faktur:

1. `Models/InvoiceCreationModels.cs` – `InvoiceCreationJob` (m.in. `Username`, `Password` operatora nexo,
   `DatabaseName`, `JobId`, `IdempotencyKey`) i `InvoiceCreationReport`.
2. `Services/InvoiceCreationJobQueue.cs` – nieograniczony `Channel<T>` z jednym czytelnikiem (`QueueJobAsync`, `DequeueAsync`).
3. `Services/InvoiceCreationResultStore.cs` – `ConcurrentDictionary` zleceń w toku i gotowych raportów (+ klucze idempotencji).
4. `Workers/InvoiceCreationBackgroundWorker.cs` – pętla: `DequeueAsync` → `SferaSessionGate.AcquireAsync()` →
   `new SferaEngine().Uruchom(user, pass, baza, ProductId.Subiekt)` → serwis → `resultStore.Store(raport)` + SignalR.
5. `API/BillingEndpoints.cs` – `POST /api/jobs/invoices`: walidacja → `JobId` (gdy brak) → `MarkPending` → kolejka →
   `202 {jobId}`. `GET /api/jobs/invoices/{jobId}`: `200` raport / `202` w toku / `404` nieznane.
6. `Program.cs` – `AddSingleton` kolejki i magazynu, `AddHostedService` workera, `Map*Endpoints()`.

Nowy typ zlecenia = te same sześć kroków. Typy zleceń z tym wzorcem (19): import EPP (`JobQueue`), flagi VAT biura,
import RCP, billing-snapshot, billing-clients, faktury, doręczenie faktur, liczniki kadrowe, surowe liczniki kadrowe,
ZUS właściciela, podgląd podatków, skan duplikatów, backfill (enumeracja, komentarze, KSeF), maile kadr, listy płac,
rozliczenia właścicieli, deklaracje.

Retencja wyników: `WygasajaceRaporty` (24 h) w backfillu, doręczeniu i mailach kadr; `ResultTtl` 6 h w listach płac,
rozliczeniach właścicieli i deklaracjach (wyniki zawierają nazwiska). Pozostałe magazyny trzymają raporty do restartu.

## 3. Sfera w procesie głównym

- `SferaEngine.Uruchom(login, hasło, baza, produkt)` – ustawia katalog roboczy na `NEXO_BIN_PATH`, łączy się z
  `DB_SERVER` kontem `DB_USER`/`DB_PASS`, loguje operatora nexo. `Dispose()` zwalnia sesję i licencję.
- Workery w procesie głównym trzymające `SferaSessionGate`: import EPP, flagi VAT biura (produkt Biuro), import RCP
  (Gratyfikant), billing-snapshot, billing-clients, faktury, doręczenie (Subiekt), maile kadr (Subiekt, baza
  biura), liczniki kadrowe (faza 1: cennik w bazie biura, Subiekt), skan duplikatów.
- Pozostałe workery z procesami potomnymi (sekcja 4) bramki nie biorą – każdy proces potomny ma własny stan Sfery.
- Doręczenie faktur i maile kadr – praca na dedykowanym wątku STA (`Thread.SetApartmentState(STA)`).

## 4. Procesy potomne

Uruchamiane przez `Environment.ProcessPath` z argumentem trybu; jeden proces na klienta/bazę. Powód: Sfera ma
statyczny stan i nie znosi wielokrotnych logowań w jednym długo działającym procesie. Kontrakt: JSON żądania na stdin,
JSON wyniku na stdout między znacznikami (`Program.*ResultStartMarker`/`EndMarker`), diagnostyka na stderr.

| Argument | Zlecenie (serwis rodzica) | Produkt Sfery |
|---|---|---|
| `--payroll-client-worker` | liczniki kadrowe (`PayrollCountsService`) | bez Sfery (SQL wg miesiąca listy, PPK) |
| `--raw-payroll-client-worker` | surowe liczniki kadrowe (`RawPayrollCountsService`) | Gratyfikant |
| `--zus-owner-client-worker` | ZUS właściciela (`ZusOwnerContributionService`) | Rachmistrz |
| `--tax-preview-client-worker` | podgląd podatków (`TaxPreviewService`) | Rachmistrz |
| `--listy-plac-client-worker` | naliczanie list płac (`KadryListyPlacService`) | Gratyfikant |
| `--rozliczenia-wl-client-worker` | składki ZUS właścicieli (`KadryRozliczeniaWlService`) | Rachmistrz |
| `--deklaracje-client-worker` | deklaracje ZUS i zaliczka PIT (`KadryDeklaracjeService`) | Gratyfikant |
| `--backfill-enumerate-client-worker` | backfill – enumeracja (`BackfillService`) | Rachmistrz / Rewizor |
| `--backfill-write-comments-worker` | backfill – zapis linków w komentarzach | Rachmistrz / Rewizor |
| `--backfill-write-ksef-worker` | backfill – zapis numerów KSeF | Rachmistrz / Rewizor |
| `--diag-kontekst-okresu` | ręczna diagnostyka (`KontekstOkresuDiagnostyka`), nic nie zapisuje; `--db`, `--user`, `[--data]`, hasło z `NEXO_DIAG_PASS` albo z konsoli | Rachmistrz |

Każda gałąź woła `LoadEnvironment()` i `RegisterNexoRuntimeResolvers()` w `Main`, **przed** metodą `Run*Worker()`
(JIT rozwiązuje typy `InsERT.*` przy wejściu do metody).

## 5. Endpointy

Wszystkie poza `/ping` wymagają nagłówka `X-Nexo-Bridge-Api-Key`, o ile `NEXO_BRIDGE_API_KEY` jest ustawiony.
„Kolejka” = `POST` zwraca `202 {jobId}`, wynik pod `GET .../{jobId}` (200 / 202 w toku / 404) i/lub przez SignalR.
„SQL” = odpowiedź synchroniczna, bez Sfery, konto `DB_READ_USER` (wyjątek: raporty biura – `DB_USER`, `ApplicationIntent=ReadOnly`).

### Narzędziowe

| Trasa | Opis |
|---|---|
| `GET /ping` | Healthcheck, bez klucza. |
| `GET /api/logs/nexo-bridge` (alias `GET /api/integrations/nexo-bridge/log`) | Fragment logu: `before` (ISO-8601), `windowSeconds` (domyślnie 90, max 3600), `activity`. |
| `/progressHub` | SignalR – postęp i raporty zleceń. |

### Import do ksiąg klientów

| Trasa | Opis |
|---|---|
| `POST /api/jobs/import` | Import plików EPP (+ załączniki PDF, numery/kody KSeF) do Rachmistrza lub Rewizora (`product`), dekretacja, opcjonalnie kalkulacje VAT/VAT-UE. Kolejka; wynik tylko przez SignalR (`ReceiveTaxReport`). |
| `POST /api/jobs/duplicate-scan`, `GET .../{jobId}` | Roczny skan duplikatów faktur w bazie klienta. |
| `POST /api/jobs/backfill-enumerate`, `GET .../{jobId}` | Backfill: lista zapisów do uzupełnienia (opcjonalnie z obecnym numerem KSeF). |
| `POST /api/jobs/backfill-write-comments`, `GET .../{jobId}` | Backfill: zapis linków do podglądu faktur w komentarzach. |
| `POST /api/jobs/backfill-write-ksef`, `GET .../{jobId}` | Backfill: zapis numerów KSeF w zaksięgowanych zapisach (Rachmistrz: KPiR/VAT/EP; Rewizor: DK + zapis VAT). |
| `POST /api/jobs/tax-preview`, `GET .../{jobId}` | Podgląd podatków klientów (proces potomny na klienta). |

### Baza biura – klienci, rozliczenia, faktury

| Trasa | Opis |
|---|---|
| `POST /api/jobs/office-vat-flags`, `.../by-nip`, `GET /api/jobs/office-vat-flags/{jobId}` | Flagi VAT/VAT-UE i opiekunowie klientów biura (Sfera, produkt Biuro). |
| `POST /api/jobs/office-database-names`, `GET .../{jobId}` | Mapa klient biura → nazwa bazy nexo. |
| `POST /api/jobs/office-jdg-list`, `GET .../{jobId}` | Lista JDG wśród klientów biura. |
| `POST /api/jobs/billing-snapshot`, `GET .../{jobId}` | Konfiguracja rozliczeń klienta (stawki, typ płatności) z Subiekta. |
| `POST /api/jobs/billing-clients`, `GET .../{jobId}` | Lista klientów do rozliczenia. |
| `POST /api/jobs/invoices`, `GET .../{jobId}` | Wystawienie FS w Subiekcie. `idempotencyKey` w pamięci → 409 `DUPLICATE`; klucz zwalniany, gdy zlecenie padło bez zapisu dokumentu. |
| `POST /api/jobs/invoice-delivery`, `GET .../{jobId}` | KSeF (wygenerowanie e-faktury → przekazanie do wysyłki → sprawdzenie przetworzenia) i/lub mail z PDF. |
| `POST /api/office-reports/payroll-costs` | SQL: koszt pracodawcy z list płac/rachunków za miesiąc listy. |
| `POST /api/office-reports/sales-invoices` | SQL: FS z pozycjami wystawione w miesiącu. |
| `POST /api/office-reports/client-emails` | SQL: adresy e-mail klientów biura. |
| `POST /api/office-reports/client-features` | SQL: cechy klientów biura. |

### Liczniki do faktur (kadry i płace)

| Trasa | Opis |
|---|---|
| `POST /api/jobs/payroll-counts`, `GET .../{jobId}` | Pozycje kadrowo-płacowe wg cennika biura i miesiąca listy (+ PPK). |
| `POST /api/jobs/raw-payroll-counts`, `GET .../{jobId}` | Surowe liczby rachunków i wypłat z baz Gratyfikanta. |
| `POST /api/jobs/zus-owner-contributions`, `GET .../{jobId}` | Naliczenia ZUS właściciela. |
| `POST /api/payroll-groups` | SQL: grupy list płac (z tytułów list) i liczby wypłat/rachunków w grupach (`monthsBack` 1–36). |

### Kadry

| Trasa | Opis |
|---|---|
| `POST /api/kadry/podstawy-zus` | SQL: podstawy składek ZUS pracowników za miesiąc. |
| `POST /api/kadry/potracenia/lista`, `/szczegoly` | SQL: potrącenia komornicze (lista bez PESEL; szczegóły z PESEL i adresami do pisma). |
| `POST /api/kadry/obecnosc/odczyt` | SQL: które firmy mają pracę kadr w miesiącu. |
| `POST /api/kadry/szczegoly-firmy` | SQL: szczegóły kadrowe jednej firmy za miesiąc. |
| `POST /api/kadry/maile/podglad`, `/stan` | SQL: podgląd maili ZUS/PIT do klientów i stan wysłanych. |
| `POST /api/jobs/kadry-maile`, `GET .../{jobId}` | Kolejka: zapis maili w bazie biura przez Sferę (Subiekt, wątek STA); nadawca tylko `KADRY_MAILE_SENDER`. |
| `POST /api/kadry/ezla/pobierz` | Pobranie zwolnień e-ZLA z ZUS (tylko podgląd, zwraca PESEL-e). Bez `NEXO_BRIDGE_API_KEY` → 503. |
| `POST /api/kadry/listy-plac/nalicz`, `GET .../{jobId}` | Zapis: naliczenie list płac i rachunków (listy nigdy nie są zatwierdzane). Klucz API wymagany (503), 409 przy drugim zleceniu dla tej samej firmy i miesiąca. |
| `POST /api/kadry/rozliczenia-wlascicielskie/nalicz`, `GET .../{jobId}` | Zapis: zbiorcze naliczenie składek ZUS właścicieli. Klucz API wymagany, 409 jak wyżej. |
| `POST /api/kadry/deklaracje/utworz`, `GET .../{jobId}` | Zapis: deklaracja rozliczeniowa ZUS i zaliczka PIT od wypłat. Klucz API wymagany, 409 jak wyżej. |

### KZM i sprawozdania

| Trasa | Opis |
|---|---|
| `POST /api/kzm/odczyt` | SQL: stan deklaracji klientów do kontroli zamknięcia miesiąca. |
| `POST /api/kzm/finanse` | SQL (tylko odczyt, osobny od `/odczyt`): fakty do kontroli RZiS i CIT - rok obrachunkowy, wyliczone RZiS, obroty kont wynikowych, podpięcia kont do RZiS i CIT, zaliczki CIT. Oceny liczy Klasyfikator. |
| `POST /api/sprawozdania/przeglad` | SQL: które bazy mają bilans/RZiS za rok. |
| `POST /api/sprawozdania/lista` | SQL: wszystkie wyliczone bilanse i RZiS jednej bazy za rok. |
| `POST /api/sprawozdania/szczegoly` | SQL: kwoty wybranej pary, obroty konta 010, dane firmy, zasady rachunkowości. |

### RCP (czas pracy → Gratyfikant)

| Trasa | Opis |
|---|---|
| `POST /api/rcp/jobs/import` | Kolejka: import przesłanej ewidencji do Gratyfikanta. |
| `POST /api/rcp/jobs/import-from-source` | Kolejka: pobranie ewidencji z `RCP_SOURCE_URL` i import. |
| `GET /api/rcp/jobs/{jobId}` | Wynik importu RCP. |
| `GET /api/rcp/employee-mappings`, `GET .../databases/{databaseName}` | Odczyt mapowania pracowników (`employee-mappings.json`). |
| `PUT /api/rcp/employee-mappings`, `PUT .../databases/{databaseName}` | Zapis mapowania (całość / jedna baza). |
| `POST .../databases/{databaseName}/employees` | Dodanie pracowników do mapowania bazy. |
| `POST .../databases/{databaseName}/sync-from-timesheet` | Uzupełnienie mapowania na podstawie ewidencji. |
