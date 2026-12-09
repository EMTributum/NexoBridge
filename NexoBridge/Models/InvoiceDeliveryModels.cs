using System;
using System.Collections.Generic;

namespace NexoBridge.Models
{
    /// <summary>
    /// Doręczenie faktur sprzedaży z Subiekta biura (automat rozliczeń): wysyłka do KSeF i zaplanowanie maila do klienta.
    /// Mechanika sprawdzona w NexoBridgeKonsola (Program.KsefWysylka.cs, Program.FakturaMail.cs) 09.12.2026.
    /// </summary>
    public class InvoiceDeliveryJob
    {
        public string JobId { get; set; }
        public string Username { get; set; }
        public string Password { get; set; }
        public string DatabaseName { get; set; }

        /// <summary>Id dokumentów (DokumentDS.Id) - tylko faktury, które wystawił automat (strażnik po stronie mostu).</summary>
        public List<int> InvoiceIds { get; set; } = new();

        /// <summary>false = tylko odczyt stanu KSeF (nic nie wysyła).</summary>
        public bool SendKsef { get; set; } = true;

        /// <summary>false = tylko odczyt stanu maila (nic nie tworzy ani nie planuje).</summary>
        public bool SendEmail { get; set; } = true;

        /// <summary>Konto pocztowe nexo, z którego idzie mail (domyślnie konto "Biuro").</summary>
        public string MailAccountAddress { get; set; } = "biuro@emtributum.pl";

        /// <summary>Wystawca faktur automatu (DokumentDS.Wystawil) - faktur innych wystawców most nie wysyła.</summary>
        public string RequiredIssuer { get; set; } = "Robot UiPath";
    }

    public class InvoiceDeliveryReport
    {
        public string JobId { get; set; }
        public string Status { get; set; } = "SUCCESS";
        public string Message { get; set; }
        public List<InvoiceDeliveryItem> Items { get; set; } = new();
        public DateTime CreatedAt { get; set; } = DateTime.Now;
    }

    public class InvoiceDeliveryItem
    {
        public int InvoiceId { get; set; }
        public string InvoiceNumber { get; set; }

        /// <summary>accepted (numer KSeF nadany) / sent (przekazana, czeka na numer) / failed / not_sent (tryb odczytu).</summary>
        public string KsefStatus { get; set; }
        public string KsefNumber { get; set; }
        public DateTime? KsefAcceptedAt { get; set; }
        public string KsefMessage { get; set; }

        /// <summary>
        /// sent (w "Wysłanych") / scheduled (zaplanowana - wyśle otwarty Subiekt osoby z dostępem do konta) /
        /// draft (szkic) / no_recipient / failed / skipped (bez numeru KSeF maila nie wysyłamy) / not_sent (tryb odczytu).
        /// </summary>
        public string EmailStatus { get; set; }
        public string EmailTo { get; set; }
        public DateTime? EmailScheduledAt { get; set; }
        public DateTime? EmailSentAt { get; set; }
        public string EmailMessage { get; set; }
    }
}
