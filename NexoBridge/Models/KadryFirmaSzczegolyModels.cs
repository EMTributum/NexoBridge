using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace NexoBridge.Models
{
    // Modele synchronicznego odczytu szczegółów kadrowych jednej firmy (bazy Gratyfikanta) za miesiąc -
    // patrz KadryFirmaSzczegolySqlService. Bez PESEL i adresów. Kwoty jako decimal (JSON number, bez zaokrąglania).
    // Wszystkie sekcje są niezależne: błąd jednej daje null + krótki komunikat w SectionErrors.

    /// <summary>POST /api/kadry/szczegoly-firmy</summary>
    public class KadryFirmaSzczegolyRequest
    {
        public string DatabaseName { get; set; }
        public int PeriodYear { get; set; }
        public int PeriodMonth { get; set; }

        /// <summary>Początek okna kończących się umów, RRRR-MM-DD.</summary>
        public string EndingFrom { get; set; }

        /// <summary>Długość okna w dniach (1-365); brak = 30.</summary>
        public int? EndingDays { get; set; }
    }

    public class KadryFirmaSzczegolyResponse
    {
        /// <summary>"OK" albo "ERROR".</summary>
        public string Status { get; set; } = "OK";

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string ErrorCode { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string Message { get; set; }

        public KadryFirmaListsSection Lists { get; set; }
        public KadryFirmaContractsSection Contracts { get; set; }
        public KadryFirmaEndingSection Ending { get; set; }
        public KadryFirmaDeclarationsSection Declarations { get; set; }

        /// <summary>Klucze: lists, contracts, ending, declarations - tylko sekcje, które się nie udały.</summary>
        public Dictionary<string, string> SectionErrors { get; set; } = new();
    }

    public class KadryFirmaListsSection
    {
        public int ListCount { get; set; }
        public int UnapprovedCount { get; set; }
        public int PayoutCount { get; set; }
        public int BillCount { get; set; }
        public decimal Gross { get; set; }
        public decimal Net { get; set; }
        public decimal ToPay { get; set; }
        public decimal Pit { get; set; }
        public decimal PpkEmployer { get; set; }
        public decimal PpkEmployee { get; set; }
        public decimal ZusEmployee { get; set; }
        public decimal ZusEmployer { get; set; }
        public decimal Funds { get; set; }
        public decimal Health { get; set; }
        public decimal EmployerCost { get; set; }
        public List<KadryFirmaListItem> Items { get; set; } = new();
    }

    public class KadryFirmaListItem
    {
        public string Number { get; set; }
        public string Title { get; set; }

        /// <summary>"payroll" (lista płac) albo "bills" (lista rachunków).</summary>
        public string Kind { get; set; }
        public bool Approved { get; set; }
        public int PayoutCount { get; set; }
        public int BillCount { get; set; }
        public decimal Gross { get; set; }
        public decimal ToPay { get; set; }
    }

    /// <summary>Liczba różnych osób z umową aktywną w miesiącu wg rodzaju umowy.</summary>
    public class KadryFirmaContractsSection
    {
        public int Employment { get; set; }
        public int Mandate { get; set; }
        public int Work { get; set; }
        public int Other { get; set; }
        public int TotalPersons { get; set; }
    }

    public class KadryFirmaEndingSection
    {
        /// <summary>RRRR-MM-DD</summary>
        public string From { get; set; }
        public int Days { get; set; }
        public List<KadryFirmaEndingItem> Items { get; set; } = new();
    }

    public class KadryFirmaEndingItem
    {
        /// <summary>Imię i nazwisko.</summary>
        public string Name { get; set; }

        /// <summary>"employment" | "mandate" | "work" | "other"</summary>
        public string Category { get; set; }
        public string TypeName { get; set; }
        public string KindName { get; set; }

        /// <summary>Ostatni dzień obowiązywania, RRRR-MM-DD.</summary>
        public string EndDate { get; set; }

        /// <summary>Pracownik ma już umowę zaczynającą się po końcu tej umowy.</summary>
        public bool HasNextContract { get; set; }
    }

    public class KadryFirmaDeclarationsSection
    {
        public List<KadryFirmaZusDeclaration> Zus { get; set; } = new();
        public KadryFirmaPit4 Pit4 { get; set; } = new();
    }

    /// <summary>Jedna deklaracja DRA (DeklaracjeZUS + DeklaracjeDRA); bez DRA numer i kwoty są puste.</summary>
    public class KadryFirmaZusDeclaration
    {
        public string Number { get; set; }
        public bool? ForEmployees { get; set; }

        /// <summary>Data naliczenia, RRRR-MM-DD.</summary>
        public string CalculatedAt { get; set; }
        public bool SentToPlatnik { get; set; }
        public decimal? Social { get; set; }
        public decimal? Health { get; set; }
        public decimal? FpFgsp { get; set; }
        public decimal? Fep { get; set; }
        public int RcaCount { get; set; }
        public int RsaCount { get; set; }
    }

    /// <summary>Zaliczka miesięczna od wypłat (dawny PIT-4) - najnowsza nierobocza deklaracja okresu.</summary>
    public class KadryFirmaPit4
    {
        public bool Exists { get; set; }
        public decimal? Amount { get; set; }

        /// <summary>Prawda tylko gdy istnieją wyłącznie wersje robocze.</summary>
        public bool Draft { get; set; }
        public bool Correction { get; set; }
    }
}
