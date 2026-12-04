using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace NexoBridge.Models
{
    // Modele synchronicznego, TYLKO ODCZYTOWEGO zadania "kontrola zamknięcia miesiąca" (KZM) - patrz KzmSqlService.
    // Koperty: camelCase. Daty jako tekst: "RRRR-MM-DD" (okresy) albo "RRRR-MM-DDTHH:mm:ss" (czas lokalny serwera Nexo, bez strefy).

    /// <summary>POST /api/kzm/odczyt</summary>
    public class KzmReadRequest
    {
        [JsonPropertyName("periodYear")]
        public int PeriodYear { get; set; }

        [JsonPropertyName("periodMonth")]
        public int PeriodMonth { get; set; }

        /// <summary>Bazy klientów do odczytu (nip + techniczna nazwa bazy Nexo_*) - ten sam kształt co w odczytach kadrowych.</summary>
        [JsonPropertyName("clientDatabases")]
        public List<KadryClientDatabase> ClientDatabases { get; set; }
    }

    public class KzmReadResponse
    {
        [JsonPropertyName("periodYear")]
        public int PeriodYear { get; set; }

        [JsonPropertyName("periodMonth")]
        public int PeriodMonth { get; set; }

        [JsonPropertyName("items")]
        public List<KzmClientResult> Items { get; set; } = new();
    }

    public static class KzmStatus
    {
        public const string Ok = "OK";
        public const string Failed = "FAILED";
    }

    /// <summary>Wynik odczytu jednej bazy klienta. Błąd jednej bazy daje FAILED tylko dla niej.</summary>
    public class KzmClientResult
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

        /// <summary>OkresyRozliczenVAT.Metoda ostatniego okresu sprzed końca miesiąca (obserwacja: 4 = kwartalna) albo null.
        /// Rodzaju okresu NIE zwracamy - nie rozstrzyga, czy klient jest czynnym podatnikiem VAT (to bierze panel z flag VAT).</summary>
        [JsonPropertyName("vatMethod")]
        public int? VatMethod { get; set; }

        /// <summary>Firmy.MojaFirma_FormaPrawna własnej firmy (wiersz z wartością NOT NULL): 1 = osoba fizyczna (JDG, gospodarstwo rolne),
        /// 0 = wszystkie pozostałe (spółki, fundacje, stowarzyszenia...) albo null, gdy brak wiersza. Dokładną formę panel odróżnia po nazwie.</summary>
        [JsonPropertyName("legalFormCode")]
        public int? LegalFormCode { get; set; }

        /// <summary>Deklaracje kończące się w miesiącu (okres do 3 miesięcy): VAT (V7M/V7K), VAT-UE, zaliczki PIT/CIT, kadrowe itd.</summary>
        [JsonPropertyName("declarations")]
        public List<KzmDeclaration> Declarations { get; set; } = new();

        /// <summary>Pliki JPK z DataOd = pierwszy dzień miesiąca (wysyłkę JPK ma plik, nie deklaracja V7M).</summary>
        [JsonPropertyName("jpkFiles")]
        public List<KzmJpkFile> JpkFiles { get; set; } = new();

        /// <summary>Pola transakcji do VAT-UE za miesiąc (12, 21, 23) albo null, gdy nie ma danych.</summary>
        [JsonPropertyName("euFields")]
        public List<KzmEuField> EuFields { get; set; }

        /// <summary>Źródło danych miesięcznych: v7m, jpk albo vat8.</summary>
        [JsonPropertyName("euFieldsSource")]
        public string EuFieldsSource { get; set; }

        /// <summary>Forma opodatkowania i metoda zaliczek aktywnych wspólników (po jednym wpisie na wspólnika).</summary>
        [JsonPropertyName("pitForms")]
        public List<KzmPitForm> PitForms { get; set; } = new();

        /// <summary>Liczba deklaracji CIT (zaliczki CIT, CIT-8E) zakończonych w 12 miesiącach przed miesiącem odczytu.</summary>
        [JsonPropertyName("citDeclarationsPrevious12Months")]
        public int CitDeclarationsPrevious12Months { get; set; }

        /// <summary>Z liczby powyżej: ile to CIT-8E (estoński CIT). Zaliczki zwykłego CIT = różnica.</summary>
        [JsonPropertyName("cit8eDeclarationsPrevious12Months")]
        public int Cit8eDeclarationsPrevious12Months { get; set; }
    }

    public class KzmDeclaration
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; }

        [JsonPropertyName("isDraft")]
        public bool IsDraft { get; set; }

        [JsonPropertyName("isCorrection")]
        public bool IsCorrection { get; set; }

        /// <summary>Id podmiotu podatnika w tej bazie Nexo, zgodne z identyfikatorem w pitForms.</summary>
        [JsonPropertyName("taxpayerId")]
        public int? TaxpayerId { get; set; }

        /// <summary>StatusWysylki (200 = wysłana z UPO). Zaliczki PIT/CIT i V7M nie mają statusu wysyłki (null albo 0).</summary>
        [JsonPropertyName("sendStatus")]
        public int? SendStatus { get; set; }

        [JsonPropertyName("sentAt")]
        public string SentAt { get; set; }

        [JsonPropertyName("issuedAt")]
        public string IssuedAt { get; set; }

        [JsonPropertyName("amount")]
        public decimal? Amount { get; set; }

        [JsonPropertyName("periodFrom")]
        public string PeriodFrom { get; set; }

        [JsonPropertyName("periodTo")]
        public string PeriodTo { get; set; }
    }

    public class KzmJpkFile
    {
        [JsonPropertyName("kind")]
        public int? Kind { get; set; }

        [JsonPropertyName("isCorrection")]
        public bool IsCorrection { get; set; }

        /// <summary>200 = wysłany i potwierdzony (UPO).</summary>
        [JsonPropertyName("sendStatus")]
        public int? SendStatus { get; set; }

        [JsonPropertyName("sentAt")]
        public string SentAt { get; set; }
    }

    public class KzmEuField
    {
        /// <summary>Numer pola bez prefiksu: "12", "21", "23". WNT z VAT-8 ma kod 23.</summary>
        [JsonPropertyName("number")]
        public string Number { get; set; }

        /// <summary>Wartość pola (0, gdy pole puste lub nieczytelne).</summary>
        [JsonPropertyName("value")]
        public decimal Value { get; set; }
    }

    public class KzmPitForm
    {
        [JsonPropertyName("taxpayerId")]
        public int? TaxpayerId { get; set; }

        /// <summary>1 liniowy | 2 skala | 3 ryczałt (Wspolnicy / OkresyRozliczenPIT.FormaOpodatkowania).</summary>
        [JsonPropertyName("form")]
        public int Form { get; set; }

        /// <summary>true = zaliczki kwartalnie (MetodaOplacaniaZaliczek = 1), false = miesięcznie.</summary>
        [JsonPropertyName("quarterly")]
        public bool Quarterly { get; set; }
    }
}
