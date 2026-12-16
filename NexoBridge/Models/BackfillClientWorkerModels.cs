using System.Collections.Generic;

namespace NexoBridge.Models
{
    /// <summary>
    /// Kontrakt JSON między procesem głównym NexoBridge a procesem potomnym uruchamianym jako
    /// "NexoBridge.exe --backfill-enumerate-client-worker" (patrz Program.cs) - liczy/enumeruje
    /// dokumenty DOKŁADNIE JEDNEGO klienta w izolowanym procesie systemowym. Ten sam powód co
    /// PayrollClientWorkerRequest/PayrollCountsService.PoliczDlaKlientaWProcesie: powtarzane
    /// logowania Sfery w JEDNYM procesie psują jej stan statyczny nawet przy pełnej serializacji
    /// (SferaSessionGate) - jedyny solidny fix to świeży proces per klient.
    /// </summary>
    public class BackfillEnumerateClientWorkerRequest
    {
        public string Username { get; set; }
        public string Password { get; set; }
        public string ClientNip { get; set; }
        public string ClientName { get; set; }
        public string DatabaseName { get; set; }
        public int Year { get; set; }
        public bool IncludeLinked { get; set; }
        public bool IncludeKsef { get; set; }
        public int? Month { get; set; }
        public string Product { get; set; }
    }

    public class BackfillEnumerateClientWorkerResponse
    {
        public string Status { get; set; } // SUCCESS / FAILED
        public string Error { get; set; }
        public List<BackfillManifestRow> Rows { get; set; } = new List<BackfillManifestRow>();
        public int SkippedAlreadyLinked { get; set; }
    }

    /// <summary>Analogiczny kontrakt dla "--backfill-write-comments-worker" - dopisuje komentarze z
    /// linkiem dla WSZYSTKICH wierszy jednej bazy (DatabaseName) w jednym, izolowanym procesie.</summary>
    public class BackfillWriteCommentsClientWorkerRequest
    {
        public string Username { get; set; }
        public string Password { get; set; }
        public string DatabaseName { get; set; }
        public string Product { get; set; }
        public List<BackfillCommentRow> Rows { get; set; } = new List<BackfillCommentRow>();
    }

    public class BackfillWriteCommentsClientWorkerResponse
    {
        public string Status { get; set; } // SUCCESS / FAILED
        public string Error { get; set; }
        public int Written { get; set; }
        public int Replaced { get; set; }
        public int SkippedAlreadyLinked { get; set; }
        public int Failed { get; set; }
        public int Verified { get; set; }
        public int Unverified { get; set; }
        public List<string> Errors { get; set; } = new List<string>();
    }

    /// <summary>Wynik pojedynczego wiersza wypisywany przez "--backfill-write-comments-worker" na stdout
    /// zaraz po jego przetworzeniu (linia z BackfillWorkerRowMarker) - gdy proces zostanie zabity po
    /// przekroczeniu czasu, rodzic wie, które wiersze już zapisano.</summary>
    public class BackfillWriteCommentsRowResult
    {
        public int Index { get; set; }
        public string Status { get; set; } // written / replaced / alreadyLinked / failed
        public int? CommentId { get; set; }
        public string Error { get; set; }
    }

    /// <summary>Kontrakt dla "--backfill-write-ksef-worker" - wpisuje numery KSeF dla WSZYSTKICH wierszy jednej bazy.</summary>
    public class BackfillWriteKsefClientWorkerRequest
    {
        public string Username { get; set; }
        public string Password { get; set; }
        public string DatabaseName { get; set; }
        public string Product { get; set; }
        public List<BackfillKsefRow> Rows { get; set; } = new List<BackfillKsefRow>();
    }

    public class BackfillWriteKsefClientWorkerResponse
    {
        public string Status { get; set; } // SUCCESS / FAILED
        public string Error { get; set; }
        public int Written { get; set; }
        public int AlreadyPresent { get; set; }
        public int Conflicts { get; set; }
        public int Failed { get; set; }
        public int Verified { get; set; }
        public int Unverified { get; set; }
        public List<BackfillKsefProblem> Problems { get; set; } = new List<BackfillKsefProblem>();
    }

    /// <summary>Wynik jednego wiersza wypisywany na stdout zaraz po jego przetworzeniu (linia z BackfillWorkerRowMarker).</summary>
    public class BackfillWriteKsefRowResult
    {
        public int Index { get; set; }
        public string Status { get; set; } // written / alreadyPresent / conflict / failed
        public bool Verified { get; set; }
        public string CurrentKsef { get; set; }
        public string Error { get; set; }
    }
}
