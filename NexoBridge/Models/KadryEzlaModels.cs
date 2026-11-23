using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace NexoBridge.Models
{
    // Modele pobierania zwolnień lekarskich e-ZLA z ZUS (usługa platnikRaportyZla) - patrz KadryEzlaService.
    // TYLKO PODGLĄD: nic nie tworzy w Gratyfikancie. W odpowiedzi nigdy nie ma loginu ani haseł PUE
    // ani kodów chorób (kodChorobyA..E) - tych pól tu po prostu nie ma. Daty jako "RRRR-MM-DD".

    /// <summary>POST /api/kadry/ezla/pobierz</summary>
    public class KadryEzlaPobierzRequest
    {
        [JsonPropertyName("databaseName")]
        public string DatabaseName { get; set; }

        /// <summary>Opcjonalnie "RRRR-MM-DD" - ZUS przyjmuje maksymalnie 30 dni wstecz, starsza data jest przycinana.</summary>
        [JsonPropertyName("dateFrom")]
        public string DateFrom { get; set; }

        /// <summary>Skróty loginów (loginHash z wcześniejszych odpowiedzi), dla których w tym przebiegu NIE wolno pytać ZUS
        /// (konto biura odrzucone przy innej firmie). Gdy skrót loginu tej bazy jest na liście, zwracamy SKIPPED bez wywołania ZUS.</summary>
        [JsonPropertyName("skipLoginHashes")]
        public List<string> SkipLoginHashes { get; set; }
    }

    public static class KadryEzlaLoginStatus
    {
        /// <summary>ZUS odpowiedział kodem "0" (SUKCES) - lista raportów może być pusta.</summary>
        public const string Ok = "OK";
        /// <summary>W bazie klienta nie ma loginu lub hasła PUE (ParametryImportuEZLA) - do ZUS nie pytano.</summary>
        public const string NoCredentials = "NO_CREDENTIALS";
        /// <summary>ZUS odpowiedział błędem (np. 101 - zły login/hasło/NIP, 100 - data starsza niż 30 dni).</summary>
        public const string ZusError = "ZUS_ERROR";
        /// <summary>Błąd po naszej stronie lub sieciowy (brak NIP firmy, wyjątek połączenia, brak odpowiedzi) - nie jest to wina loginu.</summary>
        public const string Error = "ERROR";
        /// <summary>Login tej firmy był na liście skipLoginHashes - ZUS nie był pytany.</summary>
        public const string Skipped = "SKIPPED";
    }

    public class KadryEzlaPobierzResponse
    {
        [JsonPropertyName("databaseName")]
        public string DatabaseName { get; set; }

        /// <summary>NIP firmy z bazy klienta (nie jest tajny).</summary>
        [JsonPropertyName("nip")]
        public string Nip { get; set; }

        /// <summary>OK | NO_CREDENTIALS | ZUS_ERROR | ERROR | SKIPPED</summary>
        [JsonPropertyName("loginStatus")]
        public string LoginStatus { get; set; }

        /// <summary>Kod odpowiedzi ZUS ("0", "100", "101"...) - null, gdy do ZUS nie pytano albo nie było odpowiedzi.</summary>
        [JsonPropertyName("zusCode")]
        public string ZusCode { get; set; }

        [JsonPropertyName("zusDescription")]
        public string ZusDescription { get; set; }

        /// <summary>Krótki opis po polsku dla statusów NO_CREDENTIALS / ERROR.</summary>
        [JsonPropertyName("message")]
        public string Message { get; set; }

        /// <summary>Skrót SHA-256 loginu PUE (16 znaków) - pozwala klasyfikatorowi pogrupować firmy dzielące jedno konto biura.
        /// Sam login nigdy nie opuszcza NexoBridge. Null przy braku loginu.</summary>
        [JsonPropertyName("loginHash")]
        public string LoginHash { get; set; }

        /// <summary>Faktyczna data "od" wysłana do ZUS (po przycięciu do 30 dni wstecz).</summary>
        [JsonPropertyName("dateFrom")]
        public string DateFrom { get; set; }

        [JsonPropertyName("reports")]
        public List<KadryEzlaReport> Reports { get; set; } = new();

        [JsonPropertyName("leaves")]
        public List<KadryEzlaLeave> Leaves { get; set; } = new();

        /// <summary>Anulowania i skrócenia (dokumenty EzlaK) - dotyczą wcześniej wystawionych zwolnień o tej serii i numerze.</summary>
        [JsonPropertyName("cancellations")]
        public List<KadryEzlaCancellation> Cancellations { get; set; } = new();

        /// <summary>Ostrzeżenia bez danych osobowych (np. raport, którego nie udało się odczytać).</summary>
        [JsonPropertyName("warnings")]
        public List<string> Warnings { get; set; } = new();
    }

    public class KadryEzlaReport
    {
        /// <summary>Data wygenerowania raportu po stronie ZUS - razem z bazą identyfikuje raport.</summary>
        [JsonPropertyName("generatedAt")]
        public string GeneratedAt { get; set; }

        [JsonPropertyName("sizeBytes")]
        public int SizeBytes { get; set; }

        /// <summary>Czy paczkę udało się otworzyć i sparsować (złe hasło do plików, brak schematu itp. = false).</summary>
        [JsonPropertyName("parsed")]
        public bool Parsed { get; set; }

        [JsonPropertyName("parseError")]
        public string ParseError { get; set; }

        /// <summary>Liczby z nagłówka raportu ZUS (liczbaDokumentowEzla / liczbaDokumentowEzlaK).</summary>
        [JsonPropertyName("leavesCount")]
        public int LeavesCount { get; set; }

        [JsonPropertyName("cancellationsCount")]
        public int CancellationsCount { get; set; }
    }

    public class KadryEzlaLeave
    {
        [JsonPropertyName("reportGeneratedAt")]
        public string ReportGeneratedAt { get; set; }

        [JsonPropertyName("series")]
        public string Series { get; set; }

        [JsonPropertyName("number")]
        public string Number { get; set; }

        /// <summary>Status dokumentu wg ZUS (np. "wystawiony", "anulowany") - tak jak przyszedł.</summary>
        [JsonPropertyName("status")]
        public string Status { get; set; }

        [JsonPropertyName("cancelled")]
        public bool Cancelled { get; set; }

        [JsonPropertyName("issueDate")]
        public string IssueDate { get; set; }

        [JsonPropertyName("dateFrom")]
        public string DateFrom { get; set; }

        [JsonPropertyName("dateTo")]
        public string DateTo { get; set; }

        [JsonPropertyName("inHospital")]
        public bool InHospital { get; set; }

        [JsonPropertyName("hospitalFrom")]
        public string HospitalFrom { get; set; }

        [JsonPropertyName("hospitalTo")]
        public string HospitalTo { get; set; }

        /// <summary>Wskazania lekarskie (np. "leżeć w domu") - nie jest to kod choroby.</summary>
        [JsonPropertyName("medicalIndications")]
        public string MedicalIndications { get; set; }

        /// <summary>Kod pokrewieństwa przy zwolnieniu na opiekę (puste przy własnej chorobie).</summary>
        [JsonPropertyName("relationshipCode")]
        public string RelationshipCode { get; set; }

        [JsonPropertyName("pesel")]
        public string Pesel { get; set; }

        [JsonPropertyName("firstName")]
        public string FirstName { get; set; }

        [JsonPropertyName("lastName")]
        public string LastName { get; set; }

        /// <summary>Dopasowanie PESEL do pracownika w bazie klienta - null, gdy brak.</summary>
        [JsonPropertyName("employeeId")]
        public int? EmployeeId { get; set; }

        [JsonPropertyName("employeeFirstName")]
        public string EmployeeFirstName { get; set; }

        [JsonPropertyName("employeeLastName")]
        public string EmployeeLastName { get; set; }
    }

    public class KadryEzlaCancellation
    {
        [JsonPropertyName("reportGeneratedAt")]
        public string ReportGeneratedAt { get; set; }

        [JsonPropertyName("series")]
        public string Series { get; set; }

        [JsonPropertyName("number")]
        public string Number { get; set; }

        /// <summary>Nowa data końca zwolnienia (przy skróceniu) albo data zwolnienia przy anulowaniu - tak jak podał ZUS.</summary>
        [JsonPropertyName("leaveTo")]
        public string LeaveTo { get; set; }
    }
}
