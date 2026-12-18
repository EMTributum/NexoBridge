using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace NexoBridge.Models
{
    // Modele synchronicznego, TYLKO ODCZYTOWEGO zadania "kontrola RZiS i CIT" - patrz KontrolaFinansowaSqlService.
    // Kontrakt z Klasyfikatorem: docs\sprawozdania\kontrola-rzis-cit-kontrakt.md (repo KlasyfikatorFaktur).
    // Koperty: camelCase. Daty jako tekst "RRRR-MM-DD"; kwoty jako decimal; readAt jako czas UTC "RRRR-MM-DDTHH:mm:ssZ".
    // Most zwraca wyłącznie FAKTY - oceny (co jest błędem konfiguracji, anomalią itd.) liczy Klasyfikator.

    /// <summary>POST /api/kzm/finanse</summary>
    public class KzfReadRequest
    {
        [JsonPropertyName("periodYear")]
        public int PeriodYear { get; set; }

        [JsonPropertyName("periodMonth")]
        public int PeriodMonth { get; set; }

        /// <summary>Bazy klientów do odczytu (nip + techniczna nazwa bazy Nexo_*) - ten sam kształt co w KZM.</summary>
        [JsonPropertyName("clientDatabases")]
        public List<KadryClientDatabase> ClientDatabases { get; set; }
    }

    public class KzfReadResponse
    {
        [JsonPropertyName("periodYear")]
        public int PeriodYear { get; set; }

        [JsonPropertyName("periodMonth")]
        public int PeriodMonth { get; set; }

        [JsonPropertyName("items")]
        public List<KzfClientResult> Items { get; set; } = new();
    }

    public static class KzfStatus
    {
        public const string Ok = "OK";
        public const string Failed = "FAILED";

        /// <summary>Baza bez roku obrachunkowego Rewizora obejmującego cały miesiąc (albo bez tabel Rewizora).</summary>
        public const string NotApplicable = "NOT_APPLICABLE";
    }

    /// <summary>Wynik odczytu jednej bazy klienta. Błąd jednej bazy daje FAILED tylko dla niej.</summary>
    public class KzfClientResult
    {
        [JsonPropertyName("nip")]
        public string Nip { get; set; }

        [JsonPropertyName("databaseName")]
        public string DatabaseName { get; set; }

        /// <summary>OK | FAILED | NOT_APPLICABLE</summary>
        [JsonPropertyName("status")]
        public string Status { get; set; }

        /// <summary>Tylko dla FAILED i NOT_APPLICABLE (stały tekst, bez danych z bazy).</summary>
        [JsonPropertyName("error")]
        public string Error { get; set; }

        /// <summary>Rok obrachunkowy obejmujący cały miesiąc (nie zawsze kalendarzowy).</summary>
        [JsonPropertyName("fiscalYear")]
        public KzfFiscalYear FiscalYear { get; set; }

        /// <summary>Początek roku obrachunkowego (RRRR-MM-DD).</summary>
        [JsonPropertyName("analysisFrom")]
        public string AnalysisFrom { get; set; }

        /// <summary>Ostatni dzień miesiąca (RRRR-MM-DD).</summary>
        [JsonPropertyName("analysisTo")]
        public string AnalysisTo { get; set; }

        /// <summary>Instancje definicji RZiS i CIT w roku obrachunkowym (SprawozdaniaFinansowe2).</summary>
        [JsonPropertyName("statements")]
        public List<KzfStatement> Statements { get; set; } = new();

        /// <summary>Wyliczone RZiS roku kończące się w analysisTo (narastające i miesięczne), najnowsze pierwsze.</summary>
        [JsonPropertyName("computedRzis")]
        public List<KzfComputedRzis> ComputedRzis { get; set; } = new();

        /// <summary>Najnowszy wyliczony RZiS roku (dowolny okres) - do rozpoznania używanej definicji, gdy brak wyliczonego na analysisTo.</summary>
        [JsonPropertyName("latestComputedRzis")]
        public KzfLatestRzis LatestComputedRzis { get; set; }

        /// <summary>Syntetyczne konta wynikowe (Typ 3, Poziom 1) z obrotami w [analysisFrom, analysisTo].</summary>
        [JsonPropertyName("accounts")]
        public List<KzfAccount> Accounts { get; set; } = new();

        /// <summary>Zaliczki CIT i CIT-8E z okresem w roku obrachunkowym do analysisTo.</summary>
        [JsonPropertyName("taxDeclarations")]
        public List<KzfTaxDeclaration> TaxDeclarations { get; set; } = new();

        [JsonPropertyName("readAt")]
        public string ReadAt { get; set; }
    }

    public class KzfFiscalYear
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("from")]
        public string From { get; set; }

        [JsonPropertyName("to")]
        public string To { get; set; }
    }

    public class KzfStatement
    {
        [JsonPropertyName("instanceId")]
        public int InstanceId { get; set; }

        [JsonPropertyName("definitionId")]
        public int DefinitionId { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; }

        /// <summary>RZIS | CIT</summary>
        [JsonPropertyName("kind")]
        public string Kind { get; set; }
    }

    public class KzfComputedRzis
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("definitionId")]
        public int DefinitionId { get; set; }

        [JsonPropertyName("instanceId")]
        public int? InstanceId { get; set; }

        [JsonPropertyName("definitionName")]
        public string DefinitionName { get; set; }

        [JsonPropertyName("periodFrom")]
        public string PeriodFrom { get; set; }

        [JsonPropertyName("periodTo")]
        public string PeriodTo { get; set; }

        /// <summary>Data wyliczenia (Nexo zapisuje ją bez godziny).</summary>
        [JsonPropertyName("computedOn")]
        public string ComputedOn { get; set; }

        /// <summary>"Zysk (strata) netto" (w wariancie mikro "Zysk/strata netto") z kolumny bieżącej albo null, gdy brak pozycji.</summary>
        [JsonPropertyName("netProfit")]
        public decimal? NetProfit { get; set; }

        /// <summary>Wartość pozycji podatku dochodowego z kolumny bieżącej; null, gdy brak jednoznacznego pola lub wartości.</summary>
        [JsonPropertyName("incomeTaxPosition")]
        public KzfPosition IncomeTaxPosition { get; set; }

        /// <summary>Kolumna bieżąca: pozycje z wartością różną od 0 oraz pozycje mające składniki (konta) w instancji.</summary>
        [JsonPropertyName("positions")]
        public List<KzfPosition> Positions { get; set; } = new();
    }

    public class KzfPosition
    {
        [JsonPropertyName("fieldId")]
        public int FieldId { get; set; }

        [JsonPropertyName("symbol")]
        public string Symbol { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; }

        [JsonPropertyName("value")]
        public decimal Value { get; set; }
    }

    public class KzfLatestRzis
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("definitionId")]
        public int DefinitionId { get; set; }

        [JsonPropertyName("instanceId")]
        public int? InstanceId { get; set; }

        [JsonPropertyName("periodFrom")]
        public string PeriodFrom { get; set; }

        [JsonPropertyName("periodTo")]
        public string PeriodTo { get; set; }

        [JsonPropertyName("computedOn")]
        public string ComputedOn { get; set; }
    }

    public class KzfAccount
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("number")]
        public string Number { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; }

        [JsonPropertyName("debitYtd")]
        public decimal DebitYtd { get; set; }

        [JsonPropertyName("creditYtd")]
        public decimal CreditYtd { get; set; }

        [JsonPropertyName("debitMonth")]
        public decimal DebitMonth { get; set; }

        [JsonPropertyName("creditMonth")]
        public decimal CreditMonth { get; set; }

        /// <summary>Składniki ze WSZYSTKICH instancji RZiS i CIT roku; konto składnika może być analityką tego syntetyka.</summary>
        [JsonPropertyName("assignments")]
        public List<KzfAssignment> Assignments { get; set; } = new();
    }

    public class KzfAssignment
    {
        [JsonPropertyName("instanceId")]
        public int InstanceId { get; set; }

        [JsonPropertyName("fieldId")]
        public int FieldId { get; set; }

        [JsonPropertyName("fieldSymbol")]
        public string FieldSymbol { get; set; }

        [JsonPropertyName("fieldName")]
        public string FieldName { get; set; }

        /// <summary>SALDO_WN | SALDO_MA | OTHER (wtedy sens ma functionId).</summary>
        [JsonPropertyName("function")]
        public string Function { get; set; }

        [JsonPropertyName("functionId")]
        public string FunctionId { get; set; }

        [JsonPropertyName("plus")]
        public bool Plus { get; set; }

        [JsonPropertyName("componentAccountNumber")]
        public string ComponentAccountNumber { get; set; }
    }

    public class KzfTaxDeclaration
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; }

        [JsonPropertyName("periodFrom")]
        public string PeriodFrom { get; set; }

        [JsonPropertyName("periodTo")]
        public string PeriodTo { get; set; }

        [JsonPropertyName("isDraft")]
        public bool IsDraft { get; set; }

        [JsonPropertyName("isCorrection")]
        public bool IsCorrection { get; set; }

        [JsonPropertyName("amount")]
        public decimal? Amount { get; set; }
    }
}
