using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace NexoBridge.Models
{
    // Modele synchronicznego, TYLKO ODCZYTOWEGO zadania "czy kadry mają pracę w firmie" (tablica kadr) - patrz KadryObecnoscSqlService.
    // Koperty: camelCase. Most zbiera tylko fakty (liczby), regułę "firma jest na tablicy" liczy panel.

    /// <summary>POST /api/kadry/obecnosc/odczyt</summary>
    public class KadryObecnoscRequest
    {
        [JsonPropertyName("periodYear")]
        public int PeriodYear { get; set; }

        [JsonPropertyName("periodMonth")]
        public int PeriodMonth { get; set; }

        /// <summary>Bazy klientów do odczytu (nip + techniczna nazwa bazy Nexo_*) - ten sam kształt co w innych odczytach kadrowych.</summary>
        [JsonPropertyName("clientDatabases")]
        public List<KadryClientDatabase> ClientDatabases { get; set; }
    }

    public class KadryObecnoscResponse
    {
        [JsonPropertyName("periodYear")]
        public int PeriodYear { get; set; }

        [JsonPropertyName("periodMonth")]
        public int PeriodMonth { get; set; }

        [JsonPropertyName("items")]
        public List<KadryObecnoscItem> Items { get; set; } = new();
    }

    public static class KadryObecnoscStatus
    {
        public const string Ok = "OK";
        public const string Failed = "FAILED";
    }

    /// <summary>Wynik odczytu jednej bazy klienta. Błąd jednej bazy daje FAILED tylko dla niej (liczby wtedy są null).</summary>
    public class KadryObecnoscItem
    {
        [JsonPropertyName("nip")]
        public string Nip { get; set; }

        [JsonPropertyName("databaseName")]
        public string DatabaseName { get; set; }

        /// <summary>OK | FAILED</summary>
        [JsonPropertyName("status")]
        public string Status { get; set; }

        /// <summary>Tylko dla FAILED (stały tekst, bez danych z bazy).</summary>
        [JsonPropertyName("error")]
        public string Error { get; set; }

        /// <summary>Deklaracje rozliczeniowe ZUS (DRA) za miesiąc M z niezerową sumą składek.</summary>
        [JsonPropertyName("zusCurrent")]
        public int? ZusCurrent { get; set; }

        /// <summary>To samo za miesiąc M-1.</summary>
        [JsonPropertyName("zusPrevious")]
        public int? ZusPrevious { get; set; }

        /// <summary>Deklaracje "Zaliczka miesięczna od wypłat" za M (nie robocze, także z kwotą 0).</summary>
        [JsonPropertyName("pitCurrent")]
        public int? PitCurrent { get; set; }

        [JsonPropertyName("pitPrevious")]
        public int? PitPrevious { get; set; }

        /// <summary>Listy płac i rachunków (ListyWynagrodzen) za miesiąc M - powód członkostwa na tablicy.</summary>
        [JsonPropertyName("payrollCurrent")]
        public int? PayrollCurrent { get; set; }

        /// <summary>To samo za miesiąc M-1.</summary>
        [JsonPropertyName("payrollPrevious")]
        public int? PayrollPrevious { get; set; }

        /// <summary>Osoby z nową umową (o pracę albo cywilnoprawną; bez aneksów), która zaczyna się w miesiącu M - powód członkostwa.</summary>
        [JsonPropertyName("contractsStartedCurrent")]
        public int? ContractsStartedCurrent { get; set; }

        [JsonPropertyName("contractsStartedPrevious")]
        public int? ContractsStartedPrevious { get; set; }

        /// <summary>Osoby z umową (o pracę albo cywilnoprawną) obowiązującą choć jeden dzień miesiąca M - tylko informacja.</summary>
        [JsonPropertyName("contractPersons")]
        public int? ContractPersons { get; set; }

        /// <summary>Osoby z aktywnym (niezawieszonym) ubezpieczeniem właścicielskim ZUS w miesiącu M.</summary>
        [JsonPropertyName("ownerInsurances")]
        public int? OwnerInsurances { get; set; }
    }
}
