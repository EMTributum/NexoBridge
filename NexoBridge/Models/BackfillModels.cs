using System.Collections.Generic;

namespace NexoBridge.Models
{
    public class BackfillClientRef
    {
        public string Nip { get; set; }
        public string DatabaseName { get; set; }
        public string ClientName { get; set; }
        // "Rachmistrz" (domyślnie) albo "Rewizor" - produkt sesji Sfery dla bazy klienta. Przy złym produkcie
        // logowanie się nie udaje, a NexoBridge ponawia z drugim (BackfillService.EnumerateAsync).
        public string Product { get; set; }
    }

    public class BackfillEnumerateJob
    {
        public string JobId { get; set; }
        public string Username { get; set; }
        public string Password { get; set; }
        public int Year { get; set; }
        // Tryb weryfikacji/naprawy w Klasyfikatorze: zapisy, które już mają link, NIE są pomijane, tylko
        // wracają z ExistingLinks - Klasyfikator porównuje je z dopasowaniem w Scanye.
        public bool IncludeLinked { get; set; }
        // Uzupełnianie numerów KSeF: zapisy wracają z obecnym NumerKsef (także te z linkiem, jak przy IncludeLinked),
        // a Rewizor oddaje dekrety (DK) i zapisy VAT. Linków backfillu to nie dotyczy.
        public bool IncludeKsef { get; set; }
        // Opcjonalnie (1-12): tylko zapisy z tego miesiąca roku Year (miesiąc zapisu, patrz BackfillService.ResolveMonth).
        // Bez wartości - cały rok jak dotąd.
        public int? Month { get; set; }
        public List<BackfillClientRef> Clients { get; set; } = new List<BackfillClientRef>();
    }

    public class BackfillManifestRow
    {
        public string ClientNip { get; set; }
        public string DatabaseName { get; set; }
        public string EntityType { get; set; }
        public int RachmistrzId { get; set; }
        public string VendorNip { get; set; }
        public string NumerDokumentu { get; set; }
        // Warianty numeru do wyszukania w Scanye, od najbardziej prawdopodobnego (Klasyfikator sprawdza je
        // po kolei). Numer bywa zapisany jako czysty numer na zapisie albo jako etykieta "FZ 2 16446"
        // na dokumencie do księgowania - zależy od tego, jak dokument trafił do Rachmistrza.
        public List<string> NumerKandydaci { get; set; } = new List<string>();
        public int? RecordYear { get; set; }
        // Produkt, którym faktycznie udało się zalogować przy enumeracji - Klasyfikator odsyła go w BackfillCommentRow.
        public string Product { get; set; }
        // Tylko przy IncludeLinked: komentarze z linkiem do podglądu, które zapis już ma.
        public List<BackfillExistingLink> ExistingLinks { get; set; } = new List<BackfillExistingLink>();
        // Tylko przy IncludeKsef: numer KSeF zapisany teraz na zapisie księgowym (null = pusto).
        public string NumerKsef { get; set; }
        // Miesiąc zapisu ("RRRR-MM"): VAT - miesiąc rozliczenia VAT, KPiR/EP/dekret - miesiąc księgowania. Null = nieustalony.
        public string RecordMonth { get; set; }
    }

    public class BackfillExistingLink
    {
        public int CommentId { get; set; }
        public string ViewerUrl { get; set; }
        // Komentarz zawiera wyłącznie nasz link - tylko taki wolno podmienić przy naprawie.
        public bool PureLink { get; set; }
    }

    public class BackfillEnumerateReport
    {
        public string JobId { get; set; }
        public string Status { get; set; } = "PENDING";
        public string Message { get; set; }
        public List<BackfillManifestRow> Rows { get; set; } = new List<BackfillManifestRow>();
        public List<string> ClientErrors { get; set; } = new List<string>();
        public int ClientsOk { get; set; }
        public int ClientsFailed { get; set; }
        // Zapisy pominięte przy enumeracji, bo mają już komentarz z linkiem do podglądu.
        public int SkippedAlreadyLinked { get; set; }
        // Potwierdzenie dla Klasyfikatora, że ta wersja NexoBridge obsłużyła IncludeLinked (starsza zwracałaby
        // wiersze bez ExistingLinks, a naprawa dopisałaby wtedy drugi link zamiast podmienić zły).
        public bool LinkedIncluded { get; set; }
        // Potwierdzenie obsługi IncludeKsef (starsza wersja zwracałaby wiersze bez NumerKsef i wszystkie wyglądałyby na puste).
        public bool KsefIncluded { get; set; }
        // Potwierdzenie obsługi parametru Month (starsza wersja zignorowałaby go i oddała cały rok).
        public bool MonthIncluded { get; set; }
    }

    public class BackfillCommentRow
    {
        public string DatabaseName { get; set; }
        public string EntityType { get; set; }
        public int RachmistrzId { get; set; }
        public string ViewerUrl { get; set; }
        public string NumerDokumentu { get; set; }
        public string Product { get; set; }
        // Naprawa: komentarze z błędnym linkiem na tym zapisie, w których podmieniamy URL na ViewerUrl
        // (zamiast dopisywać nowy komentarz).
        public List<int> ReplaceCommentIds { get; set; } = new List<int>();
    }

    public class BackfillWriteCommentsJob
    {
        public string JobId { get; set; }
        public string Username { get; set; }
        public string Password { get; set; }
        public List<BackfillCommentRow> Rows { get; set; } = new List<BackfillCommentRow>();
    }

    public class BackfillWriteCommentsReport
    {
        public string JobId { get; set; }
        public string Status { get; set; } = "PENDING";
        public string Message { get; set; }
        public int Written { get; set; }
        public int Replaced { get; set; }
        public int SkippedAlreadyLinked { get; set; }
        public int Failed { get; set; }
        // Odczyt kontrolny po zapisie (projekcja z bazy): komentarz istnieje, wisi na właściwym zapisie, ma link.
        public int Verified { get; set; }
        public int Unverified { get; set; }
        public List<string> Errors { get; set; } = new List<string>();
    }

    // ===== Uzupełnianie numerów KSeF na zapisach księgowych =====

    public class BackfillKsefRow
    {
        public string DatabaseName { get; set; }
        // KPiR / VAT / EP (Rachmistrz) albo DK / VAT (Rewizor).
        public string EntityType { get; set; }
        public int RachmistrzId { get; set; }
        public string NumerDokumentu { get; set; }
        // Numer KSeF ze Scanye do wpisania na zapisie.
        public string KsefNumber { get; set; }
        public string Product { get; set; }
    }

    public class BackfillWriteKsefJob
    {
        public string JobId { get; set; }
        public string Username { get; set; }
        public string Password { get; set; }
        public List<BackfillKsefRow> Rows { get; set; } = new List<BackfillKsefRow>();
    }

    /// <summary>Wiersz wymagający uwagi: konflikt (w Nexo inny numer), błąd zapisu albo zapis niezweryfikowany odczytem.</summary>
    public class BackfillKsefProblem
    {
        public string DatabaseName { get; set; }
        public string EntityType { get; set; }
        public int RachmistrzId { get; set; }
        public string NumerDokumentu { get; set; }
        public string Status { get; set; } // conflict / failed / unverified
        public string Message { get; set; }
        // Przy konflikcie: numer, który w Nexo już jest (nie został nadpisany).
        public string CurrentKsef { get; set; }
    }

    public class BackfillWriteKsefReport
    {
        public string JobId { get; set; }
        public string Status { get; set; } = "PENDING";
        public string Message { get; set; }
        public int Written { get; set; }
        // Numer już był równy (np. Rewizor: zapis na dekrecie sam przeniósł go na zapis VAT).
        public int AlreadyPresent { get; set; }
        public int Conflicts { get; set; }
        public int Failed { get; set; }
        public int Verified { get; set; }
        public int Unverified { get; set; }
        public List<BackfillKsefProblem> Problems { get; set; } = new List<BackfillKsefProblem>();
    }
}
