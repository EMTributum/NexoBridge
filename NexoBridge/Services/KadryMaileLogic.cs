using NexoBridge.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace NexoBridge.Services
{
    /// <summary>Kontakt e-mail podmiotu biura (jeden wiersz Kontakty).</summary>
    public class KadryMailContact
    {
        public int SubjectId { get; set; }
        public bool Active { get; set; }
        public string Address { get; set; }
        public bool Primary { get; set; }
    }

    /// <summary>Mail z konta kadr znaleziony w bazie biura (do wykrywania dubli i stanu).</summary>
    public class KadryExistingMail
    {
        public int Id { get; set; }
        public string Subject { get; set; }
        public List<string> Recipients { get; set; } = new();
        /// <summary>Data wysłania, a dla szkicu / zaplanowanego - data utworzenia.</summary>
        public DateTime At { get; set; }
        public string Folder { get; set; }
    }

    /// <summary>
    /// Czysta logika maili kadr (bez SQL i Sfery), przeniesiona z NexoBridgeKonsola Program.KadryMaile.cs: terminy z weekendem i świętami,
    /// format kwot, kodowanie wartości w HTML, wybór adresata, wypełnianie szablonu i rozpoznawanie istniejących maili.
    /// </summary>
    public static class KadryMaileLogic
    {
        public const string DefaultOfficeDatabase = "Nexo_EMTRIBUTUM SP. Z O.O.";
        public const string DefaultSender = "kadry@emtributum.pl";
        public const string SenderEnvironmentVariable = "KADRY_MAILE_SENDER";

        /// <summary>Jedyny dozwolony nadawca: zmienna środowiskowa mostu KADRY_MAILE_SENDER, domyślnie kadry@emtributum.pl.</summary>
        public static string AllowedSender()
        {
            string configured = Environment.GetEnvironmentVariable(SenderEnvironmentVariable);
            return string.IsNullOrWhiteSpace(configured) ? DefaultSender : configured.Trim();
        }
        public const int TemplateZus = 10;
        public const int TemplatePit = 100005;
        public const string ZusSubjectPrefix = "Informacja o naliczonych sk";
        public const string PitSubjectPrefix = "Wyliczona zaliczka na podatek PIT";
        public const string NoRecipientNote = "brak e-maila w Nexo – ustal adresata";

        private static readonly string[] Months =
        {
            "styczeń", "luty", "marzec", "kwiecień", "maj", "czerwiec",
            "lipiec", "sierpień", "wrzesień", "październik", "listopad", "grudzień",
        };

        private static readonly NumberFormatInfo AmountFormat = new()
        {
            NumberDecimalSeparator = ",", NumberGroupSeparator = " ", NumberGroupSizes = new[] { 3 },
        };

        public static string MonthName(DateTime month) => $"{Months[month.Month - 1]} {month.Year}";

        /// <summary>Kwota jak w mailach nexo: "1 234,50 PLN" (separator tysięcy zwykłą spacją - do HTML zamieniana na &amp;#160;).</summary>
        public static string FormatAmount(decimal value) => value.ToString("#,##0.00", AmountFormat) + " PLN";

        /// <summary>Kodowanie wartości jak w mailach nexo: &amp; &lt; &gt; &quot; jako encje, spacja jako &amp;#160;, reszta wprost.</summary>
        public static string Html(string s)
        {
            var sb = new StringBuilder((s ?? "").Length + 8);
            foreach (char ch in s ?? "")
            {
                sb.Append(ch switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", '"' => "&quot;", ' ' => "&#160;", _ => ch.ToString() });
            }
            return sb.ToString();
        }

        public static string Nip(string nip) => new string((nip ?? "").Where(char.IsDigit).ToArray());

        // ---- zlecenie i wynik ----

        /// <summary>Walidacja żądania podglądu / wysyłki: okres, lista baz klientów (1..50), nazwa bazy biura, konto nadawcy. null = poprawne.</summary>
        public static string ValidateRequest(KadryMaileRequest request)
        {
            if (request == null || request.PeriodYear < 2000 || request.PeriodYear > 2100 || request.PeriodMonth < 1 || request.PeriodMonth > 12)
                return "Niepoprawny rok/miesiąc okresu (periodYear / periodMonth).";
            if (request.ClientDatabases == null || request.ClientDatabases.Count == 0 || request.ClientDatabases.Count > KadryMaileSqlService.MaxClientDatabases)
                return $"Brak listy baz klientów (clientDatabases) albo więcej niż {KadryMaileSqlService.MaxClientDatabases} pozycji.";
            if (!KadryMaileSqlService.IsValidDatabaseName(request.OfficeDatabase))
                return "Niepoprawna nazwa bazy biura (officeDatabase).";
            if (string.IsNullOrWhiteSpace(request.MailAccountAddress) || !request.MailAccountAddress.Contains('@'))
                return "Brak konta pocztowego nadawcy (mailAccountAddress).";
            if (!string.Equals(request.MailAccountAddress.Trim(), AllowedSender(), StringComparison.OrdinalIgnoreCase))
                return "Niedozwolone konto pocztowe nadawcy (mailAccountAddress).";
            return null;
        }

        /// <summary>Wynik dla maila, który nie wymaga zapisu w Nexo: istniejący mail (tylko jego stan) albo brak adresata.</summary>
        public static KadryMailResult ExistingOnly(string nip, KadryMailPreview p) => new()
        {
            Nip = nip, Kind = p.Kind, Payer = p.Payer, Recipient = p.Recipient, Subject = p.Subject, Amount = p.Amount,
            MessageId = p.ExistingMessageId, State = p.ExistingState, AlreadyExisted = p.ExistingMessageId != null,
            SentAt = p.ExistingState == KadryMailState.Sent ? p.ExistingAt : null,
            Error = p.ExistingMessageId == null ? (p.RecipientNote ?? NoRecipientNote) : null,
        };

        public static string Summary(IReadOnlyCollection<KadryMailResult> items) =>
            $"Maili: {items.Count}, zaplanowano: {items.Count(i => !i.AlreadyExisted && i.Error == null && i.State is KadryMailState.Scheduled or KadryMailState.Sent)}, " +
            $"już istniało: {items.Count(i => i.AlreadyExisted)}, błędów: {items.Count(i => i.Error != null)}.";

        // ---- terminy ----

        /// <summary>Najbliższy dzień roboczy: bez weekendów i świąt ustawowych w Polsce (Wigilia wolna od 2025).</summary>
        public static DateTime NextWorkday(DateTime d)
        {
            d = d.Date;
            while (d.DayOfWeek == DayOfWeek.Saturday || d.DayOfWeek == DayOfWeek.Sunday || IsHoliday(d))
            {
                d = d.AddDays(1);
            }
            return d;
        }

        public static bool IsHoliday(DateTime d)
        {
            int y = d.Year;
            DateTime easter = Easter(y);
            var holidays = new List<DateTime>
            {
                new(y, 1, 1), new(y, 1, 6), easter, easter.AddDays(1), new(y, 5, 1), new(y, 5, 3),
                easter.AddDays(49), easter.AddDays(60), new(y, 8, 15), new(y, 11, 1), new(y, 11, 11), new(y, 12, 25), new(y, 12, 26),
            };
            if (y >= 2025) holidays.Add(new DateTime(y, 12, 24));
            return holidays.Contains(d.Date);
        }

        /// <summary>Niedziela Wielkanocna (algorytm Meeusa/Jonesa/Butchera).</summary>
        public static DateTime Easter(int y)
        {
            int a = y % 19, b = y / 100, c = y % 100, d = b / 4, e = b % 4, f = (b + 8) / 25, g = (b - f + 1) / 3;
            int h = (19 * a + b - d - g + 15) % 30, i = c / 4, k = c % 4, l = (32 + 2 * e + 2 * i - h - k) % 7;
            int m = (a + 11 * h + 22 * l) / 451;
            return new DateTime(y, (h + l - 7 * m + 114) / 31, (h + l - 7 * m + 114) % 31 + 1);
        }

        /// <summary>Termin płatności składek: kod parametru deklaracji ZUS 3 = 15., 6 = 20. dnia następnego miesiąca (przesunięty z weekendu
        /// i święta); inny kod = null (mail pomijany z komunikatem).</summary>
        public static DateTime? ZusDueDate(DateTime month, int? code)
        {
            int? day = code switch { 3 => 15, 6 => 20, _ => null };
            return day == null ? null : NextWorkday(new DateTime(month.Year, month.Month, 1).AddMonths(1).AddDays(day.Value - 1));
        }

        /// <summary>Termin zaliczki PIT od wypłat: 20. dnia następnego miesiąca, przesunięty z weekendu i święta.</summary>
        public static DateTime PitDueDate(DateTime month) => NextWorkday(new DateTime(month.Year, month.Month, 1).AddMonths(1).AddDays(19));

        public static string DateText(DateTime d) => d.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);

        // ---- adresat ----

        /// <summary>Adresat: e-maile podmiotu(ów) biura z tym NIP-em; podstawowy, a bez niego - jedyny adres. Kilka aktywnych podmiotów z różnymi
        /// adresami (np. EMTRIBUTUM, AGUGU): robot nie zgaduje - brak adresata i uwaga. Zwraca (adres albo null, uwaga albo null).</summary>
        public const string InvalidRecipientNote = "niepoprawny adres e-mail w Nexo – ustal adresata w Nexo";

        private const string ForbiddenAddressChars = ";,<>()[]\\\"";

        /// <summary>Jeden poprawny adres: bez spacji, średników, przecinków, nawiasów, cudzysłowów i znaków sterujących (żeby nie powstał mail do kilku osób).</summary>
        public static bool IsSingleEmail(string address)
        {
            if (string.IsNullOrEmpty(address) || address.Length > 254) return false;
            if (address.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch) || ForbiddenAddressChars.Contains(ch))) return false;
            int at = address.IndexOf('@');
            if (at <= 0 || at != address.LastIndexOf('@') || at == address.Length - 1) return false;
            string domain = address.Substring(at + 1);
            return domain.Contains('.') && !domain.StartsWith('.') && !domain.EndsWith('.') && !domain.Contains("..");
        }

        public static (string Address, string Note) ChooseRecipient(Dictionary<string, List<KadryMailContact>> contacts, string nip)
        {
            var (address, note) = ChooseRecipientRaw(contacts, nip);
            return address != null && !IsSingleEmail(address) ? (null, InvalidRecipientNote) : (address, note);
        }

        private static (string Address, string Note) ChooseRecipientRaw(Dictionary<string, List<KadryMailContact>> contacts, string nip)
        {
            if (nip.Length == 0) return (null, "brak NIP w bazie klienta – ustal adresata");
            if (contacts == null || !contacts.TryGetValue(nip, out var list) || list.Count == 0) return (null, NoRecipientNote);

            if (list.Any(k => k.Active)) list = list.Where(k => k.Active).ToList();
            var addresses = list
                .GroupBy(k => k.SubjectId)
                .Select(g =>
                {
                    string primary = g.FirstOrDefault(k => k.Primary && !string.IsNullOrWhiteSpace(k.Address))?.Address?.Trim();
                    if (primary != null) return primary;
                    var distinct = g.Select(k => k.Address?.Trim()).Where(a => !string.IsNullOrWhiteSpace(a))
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    return distinct.Count == 1 ? distinct[0] : null;
                })
                .Where(a => a != null)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (addresses.Count == 1)
            {
                int subjects = list.Select(k => k.SubjectId).Distinct().Count();
                return (addresses[0], subjects > 1 ? $"{subjects} podmioty z tym NIP w biurze, adres jednoznaczny" : null);
            }
            if (addresses.Count == 0)
            {
                bool any = list.Any(k => !string.IsNullOrWhiteSpace(k.Address));
                return (null, any ? "kilka adresów e-mail, żaden podstawowy – ustal adresata" : NoRecipientNote);
            }
            return (null, "kilka różnych adresów e-mail (" + string.Join(", ", addresses) + ") – ustal adresata");
        }

        /// <summary>Usuwa ze złożonych maili te, które klasyfikator już ma jako zaplanowane albo wysłane (klucz: NIP + rodzaj + płatnik).</summary>
        public static void RemoveSkipped(IEnumerable<KadryMaileClientDrafts> composed, IEnumerable<KadryMailKey> skip)
        {
            var keys = new HashSet<string>((skip ?? Enumerable.Empty<KadryMailKey>()).Select(k => Key(k.Nip, k.Kind, k.Payer)));
            if (keys.Count == 0) return;
            foreach (KadryMaileClientDrafts client in composed)
            {
                client.Drafts.RemoveAll(d => keys.Contains(Key(client.Preview.Nip, d.Preview.Kind, d.Preview.Payer)));
                client.Preview.Mails = client.Drafts.Select(d => d.Preview).ToList();
            }
        }

        private static string Key(string nip, string kind, string payer) => Nip(nip) + "|" + kind + "|" + NormalizeSubject(payer);

        // ---- szablon ----

        /// <summary>Usuwa znaki sterujące (CR, LF, tabulator itd.) z wartości wstawianych do tematu i treści (nagłówek maila nie może się złamać).</summary>
        public static string StripControl(string value) => new string((value ?? "").Where(ch => !char.IsControl(ch)).ToArray());

        /// <summary>Podstawia wartości w temacie (&lt;&lt;klucz&gt;&gt;) i w treści HTML (&amp;lt;&amp;lt;klucz&amp;gt;&amp;gt;). Zwraca też ostrzeżenie o
        /// nieuzupełnionym znaczniku.</summary>
        public static (string Subject, string Html, string Warning) Fill(string subjectTemplate, string htmlTemplate, IDictionary<string, string> values)
        {
            string subject = subjectTemplate ?? "";
            string html = htmlTemplate ?? "";
            foreach (var kv in values)
            {
                string value = StripControl(kv.Value);
                subject = subject.Replace("<<" + kv.Key + ">>", value, StringComparison.Ordinal);
                html = html.Replace("&lt;&lt;" + kv.Key + "&gt;&gt;", Html(value), StringComparison.Ordinal);
            }
            string warning = subject.Contains("<<") || html.Contains("&lt;&lt;") ? "nieuzupełniony znacznik w szablonie" : null;
            return (subject, html, warning);
        }

        // ---- istniejące maile ----

        public static string NormalizeSubject(string s) => string.Join(" ", (s ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

        /// <summary>Stan maila wg folderu konta: Wysłane / Zaplanowane* / Szkice / inny.</summary>
        public static string StateFromFolder(string folder)
        {
            string f = (folder ?? "").Trim();
            if (f.Equals("Wysłane", StringComparison.OrdinalIgnoreCase)) return KadryMailState.Sent;
            if (f.StartsWith("Zaplanowane", StringComparison.OrdinalIgnoreCase)) return KadryMailState.Scheduled;
            if (f.Equals("Szkice", StringComparison.OrdinalIgnoreCase)) return KadryMailState.Draft;
            return KadryMailState.Other;
        }

        private static int StateRank(string state) => state switch
        {
            KadryMailState.Sent => 3, KadryMailState.Scheduled => 2, KadryMailState.Draft => 1, _ => 0,
        };

        /// <summary>Dubel: ZUS - mail z tym samym tematem (ma okres i płatnika); PIT - ten sam temat, ten sam adresat i data wysłania albo utworzenia
        /// z okna [początek M+1, początek M+2). Z kilku wybieramy najdalej zaawansowany (wysłany &gt; zaplanowany &gt; szkic), a potem najnowszy.</summary>
        public static KadryExistingMail FindExisting(IEnumerable<KadryExistingMail> existing, string kind, string subject, string recipient, DateTime month)
        {
            DateTime from = new DateTime(month.Year, month.Month, 1).AddMonths(1);
            DateTime to = from.AddMonths(1);   // okno PIT: [1. dzień M+1, 1. dzień M+2) - mail z innego miesiąca nie jest dublem
            string key = NormalizeSubject(subject);
            return (existing ?? Enumerable.Empty<KadryExistingMail>())
                .Where(m => NormalizeSubject(m.Subject) == key)
                .Where(m => kind == KadryMailKind.Zus
                            || (recipient != null && m.Recipients.Any(a => string.Equals(a?.Trim(), recipient, StringComparison.OrdinalIgnoreCase)) && m.At >= from && m.At < to))
                .OrderByDescending(m => StateRank(StateFromFolder(m.Folder)))
                .ThenByDescending(m => m.At)
                .FirstOrDefault();
        }

        /// <summary>Data ostatniego maila z szablonu ZUS/PIT do danego adresata (null, gdy kadry nic mu nie wysyłały w badanym okresie).</summary>
        public static DateTime? LastTemplateMail(IEnumerable<KadryExistingMail> mails, string recipient)
        {
            if (recipient == null) return null;
            var dates = (mails ?? Enumerable.Empty<KadryExistingMail>())
                .Where(m => StateFromFolder(m.Folder) == KadryMailState.Sent
                            && m.Recipients.Any(a => string.Equals(a?.Trim(), recipient, StringComparison.OrdinalIgnoreCase)))
                .Select(m => m.At).ToList();
            return dates.Count == 0 ? null : dates.Max();
        }
    }
}
