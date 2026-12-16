using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace NexoBridge.Models
{
    /// <summary>Zlecenie naliczenia list płac i rachunków JEDNEJ firmy za miesiąc (to, co kadrowa robi kreatorem
    /// "Naliczanie wynagrodzeń" w Gratyfikancie). Dane logowania operatora robota idą tak samo jak w innych zleceniach
    /// i trafiają do procesu potomnego przez stdin - nigdy do argumentów ani do logów.</summary>
    public class KadryListyPlacJob
    {
        public string JobId { get; set; }
        public string Username { get; set; }
        public string Password { get; set; }
        public string DatabaseName { get; set; }
        public int PeriodYear { get; set; }
        public int PeriodMonth { get; set; }
        /// <summary>Ręczne polecenie użytkownika: nalicz wybrany miesiąc teraz, niezależnie od terminu naliczenia umowy w Nexo.</summary>
        public bool IgnoreCalculationSchedule { get; set; }
    }

    /// <summary>Kontrakt JSON dla procesu potomnego "NexoBridge.exe --listy-plac-client-worker" (stdin).</summary>
    public class KadryListyPlacWorkerRequest
    {
        public string Username { get; set; }
        public string Password { get; set; }
        public string DatabaseName { get; set; }
        public int PeriodYear { get; set; }
        public int PeriodMonth { get; set; }
        public bool IgnoreCalculationSchedule { get; set; }
    }

    /// <summary>Stałe wyniku naliczania - kody, po których klasyfikator wybiera komunikat dla użytkownika.</summary>
    public static class KadryListyPlacStatus
    {
        /// <summary>Naliczono (utworzono listy), bez błędów pojedynczych osób.</summary>
        public const string Created = "CREATED";
        /// <summary>Listy powstały, ale część osób / umów się nie naliczyła (patrz Failures).</summary>
        public const string Partial = "PARTIAL";
        /// <summary>Gratyfikant nie miał czego naliczyć (listy za miesiąc już są albo brak umów / definicji).</summary>
        public const string NothingToDo = "NOTHING_TO_DO";
        public const string Failed = "FAILED";
    }

    public static class KadryListyPlacErrorCode
    {
        /// <summary>Nie udało się zalogować do Sfery (login operatora, baza, licencja).</summary>
        public const string LoginFailed = "LOGIN_FAILED";
        /// <summary>Ktoś ma otwarte naliczanie wynagrodzeń w tej firmie (blokada aplikacyjna nexo).</summary>
        public const string Locked = "LOCKED";
        /// <summary>Brak pliku Schemas\Sledz.xsd - bez niego silnik kończy każdą wypłatę błędem i kasuje puste listy.</summary>
        public const string MissingSchema = "MISSING_SCHEMA";
        /// <summary>Nie udało się odczytać stanu list z bazy przed naliczaniem (nic nie zostało naliczone).</summary>
        public const string ReadFailed = "READ_FAILED";
        /// <summary>Gratyfikant nie naliczył żadnej wypłaty ani rachunku.</summary>
        public const string CalculationFailed = "CALCULATION_FAILED";
        /// <summary>Inny błąd silnika naliczania.</summary>
        public const string EngineError = "ENGINE_ERROR";
        /// <summary>Proces potomny nie skończył w limicie czasu.</summary>
        public const string Timeout = "TIMEOUT";
        /// <summary>Proces potomny nie zwrócił czytelnego wyniku.</summary>
        public const string WorkerError = "WORKER_ERROR";
    }

    /// <summary>Wynik naliczania (odpowiedź procesu potomnego i treść raportu zlecenia). Bez PESEL-i i adresów.</summary>
    public class KadryListyPlacResult
    {
        public string JobId { get; set; }

        /// <summary>CREATED / PARTIAL / NOTHING_TO_DO / FAILED (KadryListyPlacStatus).</summary>
        public string Status { get; set; }

        /// <summary>Przy FAILED: kod z KadryListyPlacErrorCode.</summary>
        public string ErrorCode { get; set; }

        /// <summary>Czytelny opis po polsku (powód braku naliczenia albo błędu).</summary>
        public string Message { get; set; }

        public DateTimeOffset FinishedAt { get; set; } = DateTimeOffset.Now;

        /// <summary>Ile wypłat / rachunków naliczył Gratyfikant bez błędu w tym przebiegu.</summary>
        public int SucceededCount { get; set; }

        /// <summary>Listy za miesiąc po naliczeniu (odczyt SQL); Created = powstała w tym przebiegu.</summary>
        public List<KadryListyPlacList> Lists { get; set; } = new List<KadryListyPlacList>();

        /// <summary>Osoby / umowy, których Gratyfikant nie naliczył - z jego opisem.</summary>
        public List<KadryListyPlacFailure> Failures { get; set; } = new List<KadryListyPlacFailure>();

        /// <summary>Ostrzeżenia i błędy zgłoszone przez Gratyfikant (np. nienaliczony poprzedni miesiąc).</summary>
        public List<string> Warnings { get; set; } = new List<string>();
    }

    public class KadryListyPlacList
    {
        [JsonIgnore]
        public int Id { get; set; }

        /// <summary>Pełny numer listy, np. "LP 6/2026/11".</summary>
        public string Number { get; set; }
        public string Title { get; set; }
        public string Definition { get; set; }

        /// <summary>PAYROLL (lista płac) / BILLS (lista rachunków) / MIXED / EMPTY - wg zawartości listy.</summary>
        public string Kind { get; set; }

        /// <summary>Lista powstała w tym przebiegu (nie istniała przed naliczaniem).</summary>
        public bool Created { get; set; }
        public bool Approved { get; set; }
        public int PayoutCount { get; set; }
        public int BillCount { get; set; }
        public decimal Gross { get; set; }
        public decimal NetPay { get; set; }
        public List<KadryListyPlacPerson> People { get; set; } = new List<KadryListyPlacPerson>();
    }

    public class KadryListyPlacPerson
    {
        /// <summary>"Nazwisko Imię" - bez PESEL i adresu.</summary>
        public string Name { get; set; }
        public decimal Gross { get; set; }
        public decimal NetPay { get; set; }
    }

    public class KadryListyPlacFailure
    {
        /// <summary>Pusty, gdy błąd dotyczy całej listy.</summary>
        public string Employee { get; set; }
        public string Contract { get; set; }
        public string List { get; set; }
        public string Description { get; set; }
    }
}
