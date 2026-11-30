using System;
using System.Collections.Generic;

namespace NexoBridge.Models
{
    /// <summary>Zlecenie zbiorczego naliczenia składek ZUS właścicieli i osób współpracujących JEDNEJ firmy za miesiąc
    /// (to, co robi reguła automatyzacji nexo "Nalicz składki ZUS zbiorczo"). Dane logowania operatora robota idą tak samo
    /// jak w innych zleceniach i trafiają do procesu potomnego przez stdin - nigdy do argumentów ani do logów.</summary>
    public class KadryRozliczeniaWlJob
    {
        public string JobId { get; set; }
        public string Username { get; set; }
        public string Password { get; set; }
        public string DatabaseName { get; set; }
        public int PeriodYear { get; set; }
        public int PeriodMonth { get; set; }
    }

    /// <summary>Kontrakt JSON dla procesu potomnego "NexoBridge.exe --rozliczenia-wl-client-worker" (stdin).</summary>
    public class KadryRozliczeniaWlWorkerRequest
    {
        public string Username { get; set; }
        public string Password { get; set; }
        public string DatabaseName { get; set; }
        public int PeriodYear { get; set; }
        public int PeriodMonth { get; set; }
    }

    /// <summary>Stałe wyniku zbiorczego naliczenia - kody, po których klasyfikator wybiera komunikat dla użytkownika.</summary>
    public static class KadryRozliczeniaWlStatus
    {
        /// <summary>Naliczono składki co najmniej jednej osoby, bez błędów.</summary>
        public const string Created = "CREATED";
        /// <summary>Część osób naliczona, część z błędem (patrz People).</summary>
        public const string Partial = "PARTIAL";
        /// <summary>Nic nie było do naliczenia: brak ubezpieczeń właścicielskich w miesiącu albo wszystkie osoby mają już naliczenie.</summary>
        public const string NothingToDo = "NOTHING_TO_DO";
        public const string Failed = "FAILED";
    }

    /// <summary>Status jednej osoby w wyniku.</summary>
    public static class KadryRozliczeniaWlPersonStatus
    {
        public const string Created = "CREATED";
        /// <summary>Osoba ma już naliczenie ZUS za ten miesiąc - robot niczego nie dubluje.</summary>
        public const string Skipped = "SKIPPED_EXISTS";
        public const string Failed = "FAILED";
    }

    public static class KadryRozliczeniaWlErrorCode
    {
        /// <summary>Nie udało się zalogować do Sfery (login operatora, baza, licencja).</summary>
        public const string LoginFailed = "LOGIN_FAILED";
        /// <summary>Żadnej osoby nie udało się naliczyć.</summary>
        public const string CalculationFailed = "CALCULATION_FAILED";
        /// <summary>Błąd przy odczycie ubezpieczeń / naliczeń (nic nie zostało naliczone).</summary>
        public const string EngineError = "ENGINE_ERROR";
        /// <summary>Proces potomny nie skończył w limicie czasu.</summary>
        public const string Timeout = "TIMEOUT";
        /// <summary>Proces potomny nie zwrócił czytelnego wyniku.</summary>
        public const string WorkerError = "WORKER_ERROR";
    }

    /// <summary>Wynik naliczenia (odpowiedź procesu potomnego i treść raportu zlecenia). Bez PESEL-i i adresów.</summary>
    public class KadryRozliczeniaWlResult
    {
        public string JobId { get; set; }

        /// <summary>CREATED / PARTIAL / NOTHING_TO_DO / FAILED (KadryRozliczeniaWlStatus).</summary>
        public string Status { get; set; }

        /// <summary>Przy FAILED: kod z KadryRozliczeniaWlErrorCode.</summary>
        public string ErrorCode { get; set; }

        /// <summary>Czytelny opis po polsku (powód braku naliczenia albo błędu).</summary>
        public string Message { get; set; }

        public DateTimeOffset FinishedAt { get; set; } = DateTimeOffset.Now;

        /// <summary>Ile osób naliczono w tym przebiegu.</summary>
        public int CreatedCount { get; set; }

        /// <summary>Ile osób pominięto, bo miały już naliczenie za ten miesiąc.</summary>
        public int SkippedCount { get; set; }

        /// <summary>Ile osób skończyło błędem.</summary>
        public int FailedCount { get; set; }

        public List<KadryRozliczeniaWlPerson> People { get; set; } = new List<KadryRozliczeniaWlPerson>();

        /// <summary>Ostrzeżenia (np. składki społeczne 0 zł przy braku podstaw składek).</summary>
        public List<string> Warnings { get; set; } = new List<string>();
    }

    public class KadryRozliczeniaWlPerson
    {
        /// <summary>"Imię Nazwisko" - bez PESEL i adresu.</summary>
        public string Name { get; set; }

        /// <summary>CREATED / SKIPPED_EXISTS / FAILED (KadryRozliczeniaWlPersonStatus).</summary>
        public string Status { get; set; }

        /// <summary>Opis błędu przy FAILED.</summary>
        public string Error { get; set; }

        // Kwoty tylko dla CREATED (dla SKIPPED_EXISTS i FAILED zera).
        /// <summary>Składki na ubezpieczenia społeczne razem.</summary>
        public decimal Social { get; set; }
        public decimal Pension { get; set; }
        public decimal Disability { get; set; }
        public decimal Sickness { get; set; }
        public decimal Accident { get; set; }
        /// <summary>Fundusz Pracy.</summary>
        public decimal LaborFund { get; set; }
        /// <summary>Fundusz Gwarantowanych Świadczeń Pracowniczych.</summary>
        public decimal Fgsp { get; set; }
        public decimal Health { get; set; }
        public decimal ToPay { get; set; }

        /// <summary>Surowe składniki z Nexo (nazwa rodzaju i kwota) - do sprawdzenia, jak nazwy zostały rozpoznane.</summary>
        public List<KadryRozliczeniaWlComponent> Components { get; set; } = new List<KadryRozliczeniaWlComponent>();
    }

    public class KadryRozliczeniaWlComponent
    {
        public string Name { get; set; }
        public decimal Amount { get; set; }
    }
}
