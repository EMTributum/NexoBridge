using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace NexoBridge.Models
{
    // Modele synchronicznych odczytów sprawozdań finansowych (bilans, RZiS) z baz Nexo/Rewizor - patrz SprawozdaniaSqlService.
    // Wszystkie nazwy pól JSON w snake_case (ustalone z klasyfikatorem). Daty "RRRR-MM-DD", kwoty jako liczby.

    public class SprawozdaniaPara
    {
        [JsonPropertyName("bilans_id")]
        public int BilansId { get; set; }

        [JsonPropertyName("rzis_id")]
        public int RzisId { get; set; }
    }

    /// <summary>POST /api/sprawozdania/przeglad</summary>
    public class SprawozdaniaPrzegladRequest
    {
        [JsonPropertyName("rok")]
        public int Rok { get; set; }

        [JsonPropertyName("bazy")]
        public List<string> Bazy { get; set; }
    }

    public class SprawozdaniaPrzegladFirma
    {
        [JsonPropertyName("baza")]
        public string Baza { get; set; }

        [JsonPropertyName("liczba_bilansow")]
        public int LiczbaBilansow { get; set; }

        [JsonPropertyName("liczba_rzis")]
        public int LiczbaRzis { get; set; }

        /// <summary>null, gdy nie da się wskazać i bilansu, i RZiS.</summary>
        [JsonPropertyName("domyslna_para")]
        public SprawozdaniaPara DomyslnaPara { get; set; }

        [JsonPropertyName("odmiana_bilansu")]
        public string OdmianaBilansu { get; set; }

        [JsonPropertyName("odmiana_rzis")]
        public string OdmianaRzis { get; set; }

        /// <summary>Ogólny komunikat, gdy bazy nie udało się odczytać (szczegóły tylko w logu serwera).</summary>
        [JsonPropertyName("blad")]
        public string Blad { get; set; }
    }

    public class SprawozdaniaPrzegladResponse
    {
        [JsonPropertyName("rok")]
        public int Rok { get; set; }

        [JsonPropertyName("firmy")]
        public List<SprawozdaniaPrzegladFirma> Firmy { get; set; } = new();
    }

    /// <summary>POST /api/sprawozdania/lista</summary>
    public class SprawozdaniaListaRequest
    {
        [JsonPropertyName("baza")]
        public string Baza { get; set; }

        [JsonPropertyName("rok")]
        public int Rok { get; set; }
    }

    public class SprawozdaniaListaPozycja
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        /// <summary>"bilans" | "rzis"</summary>
        [JsonPropertyName("typ")]
        public string Typ { get; set; }

        [JsonPropertyName("nazwa")]
        public string Nazwa { get; set; }

        [JsonPropertyName("definicja")]
        public string Definicja { get; set; }

        [JsonPropertyName("odmiana")]
        public string Odmiana { get; set; }

        [JsonPropertyName("okres_od")]
        public string OkresOd { get; set; }

        [JsonPropertyName("okres_do")]
        public string OkresDo { get; set; }

        /// <summary>ISO 8601 bez strefy (czas lokalny serwera bazy), np. 2026-03-10T14:05:00.</summary>
        [JsonPropertyName("data_wyliczenia")]
        public string DataWyliczenia { get; set; }

        /// <summary>Sprawozdanie ma flagę własną.</summary>
        [JsonPropertyName("flaga")]
        public bool Flaga { get; set; }

        /// <summary>Sprawozdanie jest podpięte do wysyłki e-sprawozdania.</summary>
        [JsonPropertyName("w_wysylce")]
        public bool WWysylce { get; set; }
    }

    public class SprawozdaniaListaResponse
    {
        [JsonPropertyName("baza")]
        public string Baza { get; set; }

        [JsonPropertyName("rok")]
        public int Rok { get; set; }

        [JsonPropertyName("sprawozdania")]
        public List<SprawozdaniaListaPozycja> Sprawozdania { get; set; } = new();

        [JsonPropertyName("domyslna_para")]
        public SprawozdaniaPara DomyslnaPara { get; set; }
    }

    /// <summary>POST /api/sprawozdania/szczegoly</summary>
    public class SprawozdaniaSzczegolyRequest
    {
        [JsonPropertyName("baza")]
        public string Baza { get; set; }

        [JsonPropertyName("rok")]
        public int Rok { get; set; }

        [JsonPropertyName("bilans_id")]
        public int BilansId { get; set; }

        [JsonPropertyName("rzis_id")]
        public int RzisId { get; set; }
    }

    public class SprawozdaniaOpis
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("nazwa")]
        public string Nazwa { get; set; }

        [JsonPropertyName("definicja")]
        public string Definicja { get; set; }

        [JsonPropertyName("odmiana")]
        public string Odmiana { get; set; }

        [JsonPropertyName("okres_od")]
        public string OkresOd { get; set; }

        [JsonPropertyName("okres_do")]
        public string OkresDo { get; set; }
    }

    public class SprawozdaniaKwota
    {
        [JsonPropertyName("biezacy")]
        public decimal? Biezacy { get; set; }

        [JsonPropertyName("poprzedni")]
        public decimal? Poprzedni { get; set; }
    }

    public class SprawozdaniaFirma
    {
        [JsonPropertyName("nazwa")]
        public string Nazwa { get; set; }

        [JsonPropertyName("ulica")]
        public string Ulica { get; set; }

        [JsonPropertyName("nr_domu")]
        public string NrDomu { get; set; }

        [JsonPropertyName("nr_lokalu")]
        public string NrLokalu { get; set; }

        [JsonPropertyName("kod_pocztowy")]
        public string KodPocztowy { get; set; }

        [JsonPropertyName("miejscowosc")]
        public string Miejscowosc { get; set; }

        [JsonPropertyName("nip")]
        public string Nip { get; set; }

        [JsonPropertyName("krs")]
        public string Krs { get; set; }

        [JsonPropertyName("regon")]
        public string Regon { get; set; }

        [JsonPropertyName("pkd")]
        public List<string> Pkd { get; set; } = new();

        [JsonPropertyName("czas_trwania_od")]
        public string CzasTrwaniaOd { get; set; }

        [JsonPropertyName("czas_trwania_do")]
        public string CzasTrwaniaDo { get; set; }

        [JsonPropertyName("czas_trwania_opis")]
        public string CzasTrwaniaOpis { get; set; }

        /// <summary>Kod formy prawnej z Wprowadzenia (liczba z enuma Nexo jako tekst) albo opis "innej formy prawnej".</summary>
        [JsonPropertyName("forma_prawna")]
        public string FormaPrawna { get; set; }
    }

    /// <summary>Zasady rachunkowości z Wprowadzenia do sprawozdania - POUFNE, nie logować treści.</summary>
    public class SprawozdaniaZasady
    {
        [JsonPropertyName("omowienie")]
        public string Omowienie { get; set; }

        [JsonPropertyName("metoda_wyceny")]
        public string MetodaWyceny { get; set; }

        [JsonPropertyName("ustalenie_wyniku")]
        public string UstalenieWyniku { get; set; }

        [JsonPropertyName("sposob_sporzadzenia")]
        public string SposobSporzadzenia { get; set; }

        [JsonPropertyName("uproszczenia_mala")]
        public string UproszczeniaMala { get; set; }

        [JsonPropertyName("zasady_mikro")]
        public string ZasadyMikro { get; set; }

        /// <summary>true = istnieją okoliczności zagrażające kontynuacji działalności; null = brak danych.</summary>
        [JsonPropertyName("kontynuacja_zagrozona")]
        public bool? KontynuacjaZagrozona { get; set; }

        [JsonPropertyName("opis_zagrozenia")]
        public string OpisZagrozenia { get; set; }
    }

    public class SprawozdaniaSzczegolyResponse
    {
        [JsonPropertyName("bilans")]
        public SprawozdaniaOpis Bilans { get; set; }

        [JsonPropertyName("rzis")]
        public SprawozdaniaOpis Rzis { get; set; }

        /// <summary>true tylko dla bilansu standardowego / CIT estońskiego / małych i RZiS porównawczego (standardowego i małych) / kalkulacyjnego.</summary>
        [JsonPropertyName("obslugiwane")]
        public bool Obslugiwane { get; set; }

        /// <summary>Wszystkie klucze zawsze obecne; null w polach, których nie dało się ustalić.</summary>
        [JsonPropertyName("kwoty")]
        public Dictionary<string, SprawozdaniaKwota> Kwoty { get; set; } = new();

        [JsonPropertyName("obroty_ma_010")]
        public decimal? ObrotyMa010 { get; set; }

        /// <summary>Zwiększenia środków trwałych w roku (obroty Wn kont 010/011, dekrety i PK, bez BO i miesiąca 13).</summary>
        [JsonPropertyName("obroty_wn_010")]
        public decimal? ObrotyWn010 { get; set; }

        /// <summary>Saldo kont 010/011 na koniec okresu (z BO); null, gdy brak zapisów na tych kontach.</summary>
        [JsonPropertyName("srodki_trwale_brutto")]
        public decimal? SrodkiTrwaleBrutto { get; set; }

        /// <summary>Saldo kont 070/071 na koniec okresu jako wartość dodatnia; null, gdy brak zapisów.</summary>
        [JsonPropertyName("umorzenie_srodkow_trwalych")]
        public decimal? UmorzenieSrodkowTrwalych { get; set; }

        /// <summary>Średnioroczne zatrudnienie w etatach za rok sprawozdania (Gratyfikant w tej samej bazie); null, gdy brak danych.</summary>
        [JsonPropertyName("zatrudnienie_srednioroczne")]
        public decimal? ZatrudnienieSrednioroczne { get; set; }

        [JsonPropertyName("firma")]
        public SprawozdaniaFirma Firma { get; set; }

        [JsonPropertyName("zasady")]
        public SprawozdaniaZasady Zasady { get; set; }

        [JsonPropertyName("braki")]
        public List<string> Braki { get; set; } = new();
    }
}
