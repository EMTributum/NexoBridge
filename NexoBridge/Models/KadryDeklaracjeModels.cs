using System;
using System.Collections.Generic;

namespace NexoBridge.Models
{
    /// <summary>Zlecenie utworzenia deklaracji rozliczeniowej ZUS i zaliczki miesięcznej od wypłat (dawny PIT-4) JEDNEJ firmy za miesiąc
    /// (krok 3 tablicy kadr). Dane logowania operatora robota idą do procesu potomnego przez stdin - nigdy do argumentów ani do logów.</summary>
    public class KadryDeklaracjeJob
    {
        public string JobId { get; set; }
        public string Username { get; set; }
        public string Password { get; set; }
        public string DatabaseName { get; set; }
        public int PeriodYear { get; set; }
        public int PeriodMonth { get; set; }
    }

    /// <summary>Kontrakt JSON dla procesu potomnego "NexoBridge.exe --deklaracje-client-worker" (stdin).</summary>
    public class KadryDeklaracjeWorkerRequest
    {
        public string Username { get; set; }
        public string Password { get; set; }
        public string DatabaseName { get; set; }
        public int PeriodYear { get; set; }
        public int PeriodMonth { get; set; }
    }

    /// <summary>Stałe wyniku - kody, po których klasyfikator wybiera komunikat dla użytkownika.</summary>
    public static class KadryDeklaracjeStatus
    {
        /// <summary>Utworzono co najmniej jedną deklarację lub zaliczkę, bez błędów.</summary>
        public const string Created = "CREATED";
        /// <summary>Część utworzona, część z błędem.</summary>
        public const string Partial = "PARTIAL";
        /// <summary>Nic nowego: deklaracje już istnieją, nie ma czego tworzyć albo nie ma wypłat.</summary>
        public const string NothingToDo = "NOTHING_TO_DO";
        /// <summary>Za miesiąc są niezatwierdzone listy płac/rachunków - robot niczego nie tworzy (status informacyjny, nie błąd).</summary>
        public const string UnapprovedLists = "UNAPPROVED_LISTS";
        public const string Failed = "FAILED";
    }

    /// <summary>Status jednej deklaracji ZUS i zaliczki.</summary>
    public static class KadryDeklaracjeItemStatus
    {
        public const string Created = "CREATED";
        /// <summary>Deklaracja / zaliczka za ten miesiąc już istnieje - robot niczego nie dubluje.</summary>
        public const string Skipped = "SKIPPED_EXISTS";
        /// <summary>Tylko zaliczka: za miesiąc nie ma wypłat ani rachunków, więc zaliczki nie tworzymy.</summary>
        public const string NoPayouts = "NO_PAYOUTS";
        public const string Failed = "FAILED";
    }

    public static class KadryDeklaracjeErrorCode
    {
        public const string LoginFailed = "LOGIN_FAILED";
        /// <summary>Nie udało się odczytać list płac z bazy (nic nie zostało utworzone).</summary>
        public const string ReadFailed = "READ_FAILED";
        /// <summary>Żadnej deklaracji nie udało się utworzyć.</summary>
        public const string CalculationFailed = "CALCULATION_FAILED";
        public const string Timeout = "TIMEOUT";
        public const string WorkerError = "WORKER_ERROR";
    }

    /// <summary>Wynik (odpowiedź procesu potomnego i treść raportu zlecenia). Bez PESEL-i i adresów.</summary>
    public class KadryDeklaracjeResult
    {
        public string JobId { get; set; }

        /// <summary>CREATED / PARTIAL / NOTHING_TO_DO / UNAPPROVED_LISTS / FAILED (KadryDeklaracjeStatus).</summary>
        public string Status { get; set; }

        /// <summary>Przy FAILED: kod z KadryDeklaracjeErrorCode.</summary>
        public string ErrorCode { get; set; }

        /// <summary>Czytelny opis po polsku (powód braku utworzenia albo błędu).</summary>
        public string Message { get; set; }

        public DateTimeOffset FinishedAt { get; set; } = DateTimeOffset.Now;

        /// <summary>Liczba list wynagrodzeń za miesiąc i ile z nich jest niezatwierdzonych.</summary>
        public int ListsCount { get; set; }
        public int UnapprovedListsCount { get; set; }

        /// <summary>Deklaracje rozliczeniowe ZUS (jedna na płatnika).</summary>
        public List<KadryDeklaracjeZus> Declarations { get; set; } = new List<KadryDeklaracjeZus>();

        /// <summary>true = Nexo nie zwróciło żadnej deklaracji do utworzenia ("brak deklaracji do utworzenia").</summary>
        public bool ZusNothingToCreate { get; set; }

        /// <summary>Błąd ogólny części ZUS (np. nie udało się odczytać deklaracji z Nexo).</summary>
        public string ZusError { get; set; }

        /// <summary>Zaliczka miesięczna od wypłat; null = nie dotarliśmy do tej części (np. niezatwierdzone listy).</summary>
        public KadryDeklaracjeAdvance Advance { get; set; }

        public int CreatedCount { get; set; }
        public int SkippedCount { get; set; }
        public int FailedCount { get; set; }

        public List<string> Warnings { get; set; } = new List<string>();
    }

    /// <summary>Jedna deklaracja rozliczeniowa ZUS (zestaw DRA + RCA/RZA + RSA jednego płatnika).</summary>
    public class KadryDeklaracjeZus
    {
        /// <summary>Nazwa skrócona płatnika.</summary>
        public string Payer { get; set; }

        /// <summary>CREATED / SKIPPED_EXISTS / FAILED (KadryDeklaracjeItemStatus).</summary>
        public string Status { get; set; }

        public string Error { get; set; }

        /// <summary>DRA: składki na ubezpieczenia społeczne, zdrowotne oraz FP + FGŚP.</summary>
        public decimal Social { get; set; }
        public decimal Health { get; set; }
        public decimal LaborFunds { get; set; }

        /// <summary>Liczba deklaracji imiennych RCA/RZA i RSA w zestawie.</summary>
        public int RcaCount { get; set; }
        public int RsaCount { get; set; }
    }

    /// <summary>Zaliczka miesięczna od wypłat (dokument w module deklaracji Nexo).</summary>
    public class KadryDeklaracjeAdvance
    {
        /// <summary>CREATED / SKIPPED_EXISTS / NO_PAYOUTS / FAILED (KadryDeklaracjeItemStatus).</summary>
        public string Status { get; set; }

        public string Error { get; set; }

        /// <summary>Nazwa deklaracji w Nexo.</summary>
        public string Name { get; set; }

        /// <summary>Kwota do wpłaty (KwotaZobowiazania) - dla CREATED i SKIPPED_EXISTS.</summary>
        public decimal AmountToPay { get; set; }

        /// <summary>Suma zaliczek na podatek pobranych z list płac i rachunków za miesiąc (odczyt SQL).</summary>
        public decimal WithheldFromLists { get; set; }

        /// <summary>Wynagrodzenie płatnika = pobrane z list minus kwota do wpłaty.</summary>
        public decimal PayerFee { get; set; }
    }
}
