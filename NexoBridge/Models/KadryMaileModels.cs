using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using NexoBridge.Services;

namespace NexoBridge.Models
{
    // Maile kadr do klientów (ZUS i PIT od wypłat) - podgląd (tylko odczyt SQL), wysyłka (zapis maila w bazie biura przez Sferę)
    // i odczyt stanu maili. Logika: KadryMaileLogic, odczyt: KadryMaileSqlService, zapis: KadryMaileSendService.
    // Prototypy: NexoBridgeKonsola Program.KadryMaile.cs (składanie, zgodne co do znaku z mailami kadr za 09-11.2026)
    // i Program.KadryMaileTest.cs (zapis przez Sferę, sprawdzony 10.12.2026).

    public static class KadryMailKind
    {
        public const string Zus = "ZUS";
        public const string Pit = "PIT";
    }

    /// <summary>Stan maila w Nexo: draft (Szkice) | scheduled (Zaplanowane) | sent (Wysłane) | other (inny folder) | none (brak maila).</summary>
    public static class KadryMailState
    {
        public const string None = "none";
        public const string Draft = "draft";
        public const string Scheduled = "scheduled";
        public const string Sent = "sent";
        public const string Other = "other";
    }

    /// <summary>POST /api/kadry/maile/podglad</summary>
    public class KadryMaileRequest
    {
        [JsonPropertyName("periodYear")]
        public int PeriodYear { get; set; }

        [JsonPropertyName("periodMonth")]
        public int PeriodMonth { get; set; }

        [JsonPropertyName("clientDatabases")]
        public List<KadryClientDatabase> ClientDatabases { get; set; }

        /// <summary>Baza biura z szablonami, kontaktami i wysłanymi mailami (domyślnie baza EMTRIBUTUM).</summary>
        [JsonPropertyName("officeDatabase")]
        public string OfficeDatabase { get; set; } = KadryMaileLogic.DefaultOfficeDatabase;

        /// <summary>Konto pocztowe nadawcy (domyślnie kadry@emtributum.pl).</summary>
        [JsonPropertyName("mailAccountAddress")]
        public string MailAccountAddress { get; set; } = KadryMaileLogic.DefaultSender;

        /// <summary>Maile (firma + rodzaj + płatnik), które klasyfikator ma już zapisane jako zaplanowane albo wysłane - most ich nie składa ponownie.</summary>
        [JsonPropertyName("skipMails")]
        public List<KadryMailKey> SkipMails { get; set; }
    }

    public class KadryMailKey
    {
        [JsonPropertyName("nip")]
        public string Nip { get; set; }

        [JsonPropertyName("kind")]
        public string Kind { get; set; }

        [JsonPropertyName("payer")]
        public string Payer { get; set; }
    }

    public class KadryMailePreviewResponse
    {
        [JsonPropertyName("periodYear")]
        public int PeriodYear { get; set; }

        [JsonPropertyName("periodMonth")]
        public int PeriodMonth { get; set; }

        [JsonPropertyName("items")]
        public List<KadryMaileClientPreview> Items { get; set; } = new();
    }

    /// <summary>Podgląd maili jednego klienta. Błąd jednej bazy daje FAILED tylko dla niej.</summary>
    public class KadryMaileClientPreview
    {
        [JsonPropertyName("nip")]
        public string Nip { get; set; }

        [JsonPropertyName("databaseName")]
        public string DatabaseName { get; set; }

        /// <summary>OK | FAILED</summary>
        [JsonPropertyName("status")]
        public string Status { get; set; }

        [JsonPropertyName("error")]
        public string Error { get; set; }

        [JsonPropertyName("mails")]
        public List<KadryMailPreview> Mails { get; set; } = new();

        /// <summary>Co pominięto i dlaczego (np. "ZUS pominięty - stary schemat", płatnik z sumą 0 zł).</summary>
        [JsonPropertyName("skipped")]
        public List<string> Skipped { get; set; } = new();

        /// <summary>Kiedy kadry ostatnio wysłały temu adresatowi mail z szablonu ZUS/PIT (w ostatnich 3 miesiącach) albo null.</summary>
        [JsonPropertyName("lastTemplateMailAt")]
        public string LastTemplateMailAt { get; set; }
    }

    public class KadryMailPreview
    {
        [JsonPropertyName("kind")]
        public string Kind { get; set; }

        /// <summary>ZUS: płatnik składek; PIT: podmiot deklaracji.</summary>
        [JsonPropertyName("payer")]
        public string Payer { get; set; }

        [JsonPropertyName("recipient")]
        public string Recipient { get; set; }

        /// <summary>Ostrzeżenie o adresacie albo "brak e-maila w Nexo – ustal adresata".</summary>
        [JsonPropertyName("recipientNote")]
        public string RecipientNote { get; set; }

        [JsonPropertyName("subject")]
        public string Subject { get; set; }

        [JsonPropertyName("amount")]
        public decimal? Amount { get; set; }

        [JsonPropertyName("dueDate")]
        public string DueDate { get; set; }

        [JsonPropertyName("warnings")]
        public List<string> Warnings { get; set; } = new();

        /// <summary>Istniejący mail kadr tego samego rodzaju (także wysłany ręcznie) - wtedy robot nowego nie tworzy.</summary>
        [JsonPropertyName("existingMessageId")]
        public int? ExistingMessageId { get; set; }

        [JsonPropertyName("existingState")]
        public string ExistingState { get; set; } = KadryMailState.None;

        [JsonPropertyName("existingAt")]
        public string ExistingAt { get; set; }
    }

    /// <summary>POST /api/jobs/kadry-maile - zlecenie wysyłki (kolejka, worker w sesji Sfery).</summary>
    public class KadryMaileJob : KadryMaileRequest
    {
        [JsonPropertyName("jobId")]
        public string JobId { get; set; }

        [JsonPropertyName("username")]
        public string Username { get; set; }

        [JsonPropertyName("password")]
        public string Password { get; set; }
    }

    public class KadryMaileReport
    {
        [JsonPropertyName("jobId")]
        public string JobId { get; set; }

        /// <summary>SUCCESS | FAILED</summary>
        [JsonPropertyName("status")]
        public string Status { get; set; } = "SUCCESS";

        [JsonPropertyName("message")]
        public string Message { get; set; }

        [JsonPropertyName("items")]
        public List<KadryMailResult> Items { get; set; } = new();

        [JsonPropertyName("createdAt")]
        public DateTime CreatedAt { get; set; } = DateTime.Now;
    }

    public class KadryMailResult
    {
        [JsonPropertyName("nip")]
        public string Nip { get; set; }

        [JsonPropertyName("kind")]
        public string Kind { get; set; }

        [JsonPropertyName("payer")]
        public string Payer { get; set; }

        [JsonPropertyName("recipient")]
        public string Recipient { get; set; }

        [JsonPropertyName("subject")]
        public string Subject { get; set; }

        [JsonPropertyName("amount")]
        public decimal? Amount { get; set; }

        [JsonPropertyName("messageId")]
        public int? MessageId { get; set; }

        /// <summary>none | draft | scheduled | sent | other</summary>
        [JsonPropertyName("state")]
        public string State { get; set; } = KadryMailState.None;

        [JsonPropertyName("sentAt")]
        public string SentAt { get; set; }

        /// <summary>true = mail już był w Nexo (np. wysłany ręcznie) - robot niczego nie utworzył.</summary>
        [JsonPropertyName("alreadyExisted")]
        public bool AlreadyExisted { get; set; }

        [JsonPropertyName("error")]
        public string Error { get; set; }
    }

    /// <summary>POST /api/kadry/maile/stan - lekki odczyt stanu maili po id wiadomości (tylko SQL).</summary>
    public class KadryMaileStateRequest
    {
        [JsonPropertyName("messageIds")]
        public List<int> MessageIds { get; set; }

        [JsonPropertyName("officeDatabase")]
        public string OfficeDatabase { get; set; } = KadryMaileLogic.DefaultOfficeDatabase;
    }

    public class KadryMaileStateItem
    {
        [JsonPropertyName("messageId")]
        public int MessageId { get; set; }

        [JsonPropertyName("state")]
        public string State { get; set; } = KadryMailState.None;

        [JsonPropertyName("sentAt")]
        public string SentAt { get; set; }
    }
}
