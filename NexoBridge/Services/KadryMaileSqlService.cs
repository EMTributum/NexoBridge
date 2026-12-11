using Microsoft.Data.SqlClient;
using NexoBridge.Models;
using Serilog;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace NexoBridge.Services
{
    /// <summary>Maile jednego klienta złożone z szablonów: podgląd (bez treści) i treść HTML do zapisu w Nexo.</summary>
    public class KadryMailDraft
    {
        public KadryMailPreview Preview { get; set; }
        public string Html { get; set; }
    }

    public class KadryMaileClientDrafts
    {
        public KadryMaileClientPreview Preview { get; set; }
        public List<KadryMailDraft> Drafts { get; set; } = new();
    }

    /// <summary>
    /// Maile kadr do klientów (ZUS i zaliczka PIT od wypłat): składanie maili z szablonów bazy biura i danych baz klientów, wykrywanie
    /// istniejących maili konta kadr oraz odczyt stanu maili. WYŁĄCZNIE SELECT na koncie DB_READ_USER (ApplicationIntent=ReadOnly), bez Sfery.
    /// Zapytania przeniesione z NexoBridgeKonsola (Program.KadryMaile.cs): 148 maili za 10.2026 zgodnych co do znaku z mailami kadr.
    /// Szablony: baza biura, SzablonyWiadomosciPocztowych 10 (ZUS) i 100005 (PIT), treść TresciWiadomosci (gzip - DECOMPRESS, UTF-8).
    /// Adresat: NIP MojejFirmy klienta -> klient biura (KlienciBiura) -> podmiot -> Kontakty e-mail. Do logów trafiają tylko baza i liczby.
    /// </summary>
    public class KadryMaileSqlService
    {
        public const int MaxClientDatabases = 50;
        public const int MaxMessageIds = 500;
        private const int CommandTimeoutSeconds = 120;
        private const string AppName = "NexoBridge-KadryMaile";
        private const string ReadWhat = "maili kadr";
        private const int LookbackMonths = 3;

        private const string TemplateSql = @"
            SELECT s.Id, s.Temat, CAST(DECOMPRESS(t.Tekst) AS varbinary(max)) AS Tresc
            FROM ModelDanychContainer.SzablonyWiadomosciPocztowych s
            JOIN ModelDanychContainer.TresciWiadomosci t ON t.Id = s.Tresc_Id
            WHERE s.Id IN (@zus, @pit)";

        private const string ContactsSql = @"
            SELECT p.Id, p.NIP, kb.Aktywny, k.Wartosc, k.Podstawowy
            FROM ModelDanychContainer.KlienciBiura kb
            JOIN ModelDanychContainer.Podmioty p ON p.Id = kb.Podmiot_Id
            JOIN ModelDanychContainer.Kontakty k ON k.Podmiot_Id = p.Id
            JOIN ModelDanychContainer.RodzajeKontaktu r ON r.Id = k.Rodzaj_Id
            WHERE r.Nazwa = 'e-mail' AND p.NIP IS NOT NULL AND p.NIP <> ''
            ORDER BY p.Id, k.Id";

        private const string ExistingSql = @"
            SELECT w.Id, w.Temat, COALESCE(w.DataWyslania, w.DataOdebrania) AS Data, f.Nazwa AS Folder,
                   (SELECT STRING_AGG(a.Adres, ',') FROM ModelDanychContainer.AdresaciWiadomosciPocztowych a
                     WHERE a.WiadomoscId = w.Id AND a.Rodzaj = 0) AS DoKogo
            FROM ModelDanychContainer.WiadomosciPocztowe w
            LEFT JOIN ModelDanychContainer.KopieWiadomosciPocztowych k ON k.WiadomoscId = w.Id
            LEFT JOIN ModelDanychContainer.FolderyPocztowe f ON f.Id = k.FolderId
            WHERE w.NadawcaAdres = @nadawca
              AND (w.Temat LIKE 'Informacja o naliczonych sk%' OR w.Temat LIKE 'Wyliczona zaliczka na podatek PIT%')
              AND COALESCE(w.DataWyslania, w.DataOdebrania) >= @od
            ORDER BY w.Id";

        private const string MyCompanySql = @"
            SELECT TOP 1 p.NIP, p.NazwaSkrocona
            FROM ModelDanychContainer.Firmy f
            JOIN ModelDanychContainer.Podmioty p ON p.Id = f.Firma_Podmiot_Id
            WHERE f.__MdmDiscriminator__ = 'MojaFirma'
            ORDER BY f.Id";

        private const string ZusSchemaSql = "SELECT COL_LENGTH('ModelDanychContainer.DeklaracjeZUS', 'Platnik_Id') AS Kolumna";

        private const string ZusSql = @"
            SELECT z.Id, h.NazwaSkrocona AS Platnik, SUM(d.KwotaSpoleczne + d.KwotaZdrowotne + d.KwotaFPiFGSP + ISNULL(d.KwotaFEP, 0)) AS Wartosc,
                   COALESCE(
                     (SELECT TOP 1 r.Numer FROM ModelDanychContainer.CentraGromadzeniaFinansow_RachunekBankowy r
                        JOIN ModelDanychContainer.Wspolnicy w ON w.Id = r.WspolnikDlaKtoregoRachunekSkladekZUSPodstawowy_Id
                        JOIN ModelDanychContainer.Osoby o ON o.Id = w.Osoba_Id
                       WHERE o.Podmiot_Id = h.PodmiotDlaKtoregoHistoria_Id),
                     (SELECT TOP 1 r.Numer FROM ModelDanychContainer.CentraGromadzeniaFinansow_RachunekBankowy r
                        JOIN ModelDanychContainer.Firmy f ON f.Id = r.MojaFirmaDlaKtorejRachunekSkladekZUSPodstawowy_Id
                       WHERE f.__MdmDiscriminator__ = 'MojaFirma')) AS KontoZUS,
                   (SELECT TOP 1 p.TerminSkladaniaDeklaracjiZUS FROM ModelDanychContainer.ParametryDeklaracjiZUS p) AS Termin
            FROM ModelDanychContainer.DeklaracjeZUS z
            JOIN ModelDanychContainer.PodmiotHistorie h ON h.Id = z.Platnik_Id
            LEFT JOIN ModelDanychContainer.DeklaracjeDRA d ON d.DeklaracjaZUS_Id = z.Id
            WHERE z.Miesiac = @month AND z.RodzajDeklaracji = 1
            GROUP BY z.Id, h.NazwaSkrocona, h.PodmiotDlaKtoregoHistoria_Id
            ORDER BY z.Id";

        private const string PitSql = @"
            SELECT TOP 1 d.Id, d.OpisSkladowychKwotyZobowiazania AS Tytuly, d.KwotaZobowiazania,
                   (SELECT TOP 1 r.Numer FROM ModelDanychContainer.CentraGromadzeniaFinansow_RachunekBankowy r
                      JOIN ModelDanychContainer.Firmy f ON f.Id = r.MojaFirmaDlaKtorejRachunekPodatkowy_Id
                     WHERE f.__MdmDiscriminator__ = 'MojaFirma' AND r.TypPodatku = 4) AS Mikrorachunek
            FROM ModelDanychContainer.Deklaracje d
            WHERE d.Nazwa LIKE 'Zaliczka miesi%od wyp%' AND d.Okres_DataPoczatkowa = @month AND d.WersjaRobocza = 0
            ORDER BY d.Id DESC";

        private static readonly Regex ForbiddenSqlRegex = new(
            @"\b(INSERT|UPDATE|DELETE|MERGE|EXEC|EXECUTE|DROP|ALTER|CREATE|TRUNCATE|GRANT|REVOKE|INTO|DBCC|BACKUP|RESTORE|SHUTDOWN|KILL)\b|;",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool IsValidDatabaseName(string name) => GratyfikantReadOnlyAccess.IsValidDatabaseName(name);

        private static Exception ConfigurationError(string message) => new KzmConfigurationException(message);

        public async Task<KadryMailePreviewResponse> PreviewAsync(KadryMaileRequest request, CancellationToken ct)
        {
            var drafts = await ComposeAsync(request, ct);
            return new KadryMailePreviewResponse
            {
                PeriodYear = request.PeriodYear,
                PeriodMonth = request.PeriodMonth,
                Items = drafts.Select(d => d.Preview).ToList(),
            };
        }

        /// <summary>Składa maile dla każdego klienta. Błąd jednej bazy klienta daje FAILED tylko dla niej; brak szablonów w bazie biura
        /// przerywa całość (InvalidOperationException).</summary>
        public async Task<List<KadryMaileClientDrafts>> ComposeAsync(KadryMaileRequest request, CancellationToken ct)
        {
            DateTime month = new(request.PeriodYear, request.PeriodMonth, 1);
            string sender = request.MailAccountAddress;
            if (!IsValidDatabaseName(request.OfficeDatabase))
            {
                throw new InvalidOperationException("Niepoprawna nazwa bazy biura.");
            }

            Dictionary<int, (string Subject, string Html)> templates;
            var contacts = new Dictionary<string, List<KadryMailContact>>();
            List<KadryExistingMail> existing;
            await using (SqlConnection office = await GratyfikantReadOnlyAccess.OpenReadOnlyConnectionAsync(request.OfficeDatabase, AppName, ReadWhat, ConfigurationError, ct))
            {
                var rows = await QueryAsync(office, TemplateSql, p =>
                {
                    p.AddWithValue("@zus", KadryMaileLogic.TemplateZus);
                    p.AddWithValue("@pit", KadryMaileLogic.TemplatePit);
                }, ct);
                templates = rows.ToDictionary(r => Convert.ToInt32(r["Id"], CultureInfo.InvariantCulture), r => (r["Temat"] as string, Utf8(r["Tresc"])));
                if (!templates.ContainsKey(KadryMaileLogic.TemplateZus) || !templates.ContainsKey(KadryMaileLogic.TemplatePit))
                {
                    throw new InvalidOperationException("Brak szablonu ZUS (10) albo PIT (100005) w bazie biura.");
                }

                foreach (var r in await QueryAsync(office, ContactsSql, null, ct))
                {
                    string nip = KadryMaileLogic.Nip(r["NIP"] as string);
                    if (nip.Length == 0) continue;
                    if (!contacts.TryGetValue(nip, out var list)) contacts[nip] = list = new List<KadryMailContact>();
                    list.Add(new KadryMailContact
                    {
                        SubjectId = Convert.ToInt32(r["Id"], CultureInfo.InvariantCulture),
                        Active = r["Aktywny"] != null && Convert.ToBoolean(r["Aktywny"], CultureInfo.InvariantCulture),
                        Address = (r["Wartosc"] as string)?.Trim(),
                        Primary = r["Podstawowy"] != null && Convert.ToBoolean(r["Podstawowy"], CultureInfo.InvariantCulture),
                    });
                }

                existing = await ReadExistingAsync(office, sender, month.AddMonths(-LookbackMonths), ct);
            }

            var result = new List<KadryMaileClientDrafts>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var client in request.ClientDatabases ?? new List<KadryClientDatabase>())
            {
                if (client != null && IsValidDatabaseName(client.DatabaseName) && !seen.Add(client.DatabaseName.Trim() + "|" + client.Nip)) continue;
                var item = new KadryMaileClientDrafts { Preview = new KadryMaileClientPreview { Nip = client?.Nip, DatabaseName = client?.DatabaseName } };
                result.Add(item);
                try
                {
                    if (client == null || !IsValidDatabaseName(client.DatabaseName))
                    {
                        throw new KzmNotFoundException("Niepoprawna nazwa bazy klienta.");
                    }

                    await using SqlConnection connection = await GratyfikantReadOnlyAccess.OpenReadOnlyConnectionAsync(client.DatabaseName.Trim(), AppName, ReadWhat, ConfigurationError, ct);
                    await ComposeClientAsync(connection, month, templates, contacts, existing, item, client.Nip, ct);
                    item.Preview.Status = KadryObecnoscStatus.Ok;
                    Log.Information("Maile kadr (Baza: {Database}, Okres: {Period}): maili {Count}, pominięto {Skipped}",
                        client.DatabaseName.Trim(), $"{request.PeriodYear}-{request.PeriodMonth:00}", item.Drafts.Count, item.Preview.Skipped.Count);
                }
                catch (KzmConfigurationException)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    item.Preview.Status = KadryObecnoscStatus.Failed;
                    item.Preview.Error = ex is KzmNotFoundException ? ex.Message
                        : ex.GetBaseException() is SqlException sql ? $"Błąd bazy danych podczas składania maili (SQL {sql.Number})."
                        : "Nie udało się złożyć maili z tej bazy (szczegóły w logu serwera).";
                    item.Preview.Mails = new();
                    item.Drafts = new();
                    Log.Warning(ex, "Maile kadr: błąd składania (Baza: {Database}): {Message}", client?.DatabaseName, ex.GetBaseException().Message);
                }
            }
            return result;
        }

        private static async Task ComposeClientAsync(
            SqlConnection c, DateTime month, Dictionary<int, (string Subject, string Html)> templates,
            Dictionary<string, List<KadryMailContact>> contacts, List<KadryExistingMail> existing, KadryMaileClientDrafts item, string requestNip, CancellationToken ct)
        {
            var myCompany = await QueryAsync(c, MyCompanySql, null, ct);
            string nip = myCompany.Count > 0 ? KadryMaileLogic.Nip(myCompany[0]["NIP"] as string) : "";
            if (nip.Length > 0 && nip != KadryMaileLogic.Nip(requestNip))
            {
                throw new KzmNotFoundException("baza Nexo należy do innej firmy");   // nie składamy maili z cudzej bazy
            }
            string declarationSubject = myCompany.Count > 0 ? myCompany[0]["NazwaSkrocona"] as string : null;
            (string recipient, string recipientNote) = KadryMaileLogic.ChooseRecipient(contacts, nip);

            var zusRows = new List<Dictionary<string, object>>();
            var schema = await QueryAsync(c, ZusSchemaSql, null, ct);
            if (schema[0]["Kolumna"] == null)
            {
                item.Preview.Skipped.Add("ZUS pominięty – stary schemat bazy (DeklaracjeZUS bez Platnik_Id)");
            }
            else
            {
                zusRows = await QueryAsync(c, ZusSql, p => p.Add("@month", System.Data.SqlDbType.Date).Value = month, ct);
            }

            foreach (var r in zusRows)
            {
                decimal value = r["Wartosc"] == null ? 0m : Convert.ToDecimal(r["Wartosc"], CultureInfo.InvariantCulture);
                string payer = r["Platnik"] as string ?? "";
                if (value == 0m)
                {
                    item.Preview.Skipped.Add($"ZUS {payer}: suma 0,00 zł – bez maila");
                    continue;
                }

                int? code = r["Termin"] == null ? null : Convert.ToInt32(r["Termin"], CultureInfo.InvariantCulture);
                DateTime? due = KadryMaileLogic.ZusDueDate(month, code);
                if (due == null)
                {
                    item.Preview.Skipped.Add($"ZUS {payer}: nieznany termin składek (kod {code?.ToString() ?? "brak"}) – bez maila");
                    continue;
                }

                var values = new Dictionary<string, string>
                {
                    ["okres deklaracji ZUS"] = KadryMaileLogic.MonthName(month),
                    ["termin platnosci skladek ZUS"] = KadryMaileLogic.DateText(due.Value),
                    ["platnik skladek ZUS"] = payer,
                    ["konto platnika skladek ZUS"] = r["KontoZUS"] as string ?? "(nie zdefiniowano)",
                    ["wartosc skladek ZUS"] = KadryMaileLogic.FormatAmount(value),
                };
                var draft = Build(KadryMailKind.Zus, payer, templates[KadryMaileLogic.TemplateZus], values, recipient, recipientNote, value, due.Value, month, existing);
                if (r["KontoZUS"] == null) draft.Preview.Warnings.Add("brak konta składek ZUS – w mailu „(nie zdefiniowano)”");
                if (zusRows.Count(z => (z["Platnik"] as string) == payer) > 1) draft.Preview.Warnings.Add("kilka deklaracji ZUS tego płatnika w miesiącu");
                item.Drafts.Add(draft);
            }

            var pit = await QueryAsync(c, PitSql, p => p.Add("@month", System.Data.SqlDbType.DateTime2).Value = month, ct);
            if (pit.Count > 0)
            {
                string titles = pit[0]["Tytuly"] as string;
                string micro = pit[0]["Mikrorachunek"] as string;
                DateTime due = KadryMaileLogic.PitDueDate(month);
                var values = new Dictionary<string, string>
                {
                    ["tytuly i kwoty zobowiazan zaliczki od wyplat PIT"] = titles ?? "",
                    ["nr rachunku odbiorcy deklaracji"] = micro ?? "",
                    ["termin platnosci deklaracji"] = KadryMaileLogic.DateText(due),
                    ["podmiot deklaracji"] = declarationSubject ?? "",
                };
                decimal? amount = pit[0]["KwotaZobowiazania"] == null ? null : Convert.ToDecimal(pit[0]["KwotaZobowiazania"], CultureInfo.InvariantCulture);
                var draft = Build(KadryMailKind.Pit, declarationSubject, templates[KadryMaileLogic.TemplatePit], values, recipient, recipientNote, amount, due, month, existing);
                if (string.IsNullOrWhiteSpace(micro)) draft.Preview.Warnings.Add("brak mikrorachunku podatkowego – rachunek w mailu pusty");
                if (string.IsNullOrWhiteSpace(titles)) draft.Preview.Warnings.Add("pusty opis tytułów i kwot zaliczki");
                item.Drafts.Add(draft);
            }

            item.Preview.Mails = item.Drafts.Select(d => d.Preview).ToList();
            DateTime? last = KadryMaileLogic.LastTemplateMail(existing, recipient);
            item.Preview.LastTemplateMailAt = last?.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        }

        private static KadryMailDraft Build(
            string kind, string payer, (string Subject, string Html) template, Dictionary<string, string> values, string recipient, string recipientNote,
            decimal? amount, DateTime due, DateTime month, List<KadryExistingMail> existing)
        {
            var (subject, html, warning) = KadryMaileLogic.Fill(template.Subject, template.Html, values);
            var preview = new KadryMailPreview
            {
                Kind = kind, Payer = payer, Recipient = recipient, RecipientNote = recipientNote, Subject = subject, Amount = amount,
                DueDate = due.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            };
            if (warning != null) preview.Warnings.Add(warning);
            KadryExistingMail found = KadryMaileLogic.FindExisting(existing, kind, subject, recipient, month);
            if (found != null)
            {
                preview.ExistingMessageId = found.Id;
                preview.ExistingState = KadryMaileLogic.StateFromFolder(found.Folder);
                preview.ExistingAt = found.At.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
            }
            return new KadryMailDraft { Preview = preview, Html = html };
        }

        private static async Task<List<KadryExistingMail>> ReadExistingAsync(SqlConnection office, string sender, DateTime from, CancellationToken ct)
        {
            var rows = await QueryAsync(office, ExistingSql, p =>
            {
                p.AddWithValue("@nadawca", sender);
                p.Add("@od", System.Data.SqlDbType.DateTime2).Value = from;
            }, ct);
            return rows.Select(r => new KadryExistingMail
            {
                Id = Convert.ToInt32(r["Id"], CultureInfo.InvariantCulture),
                Subject = r["Temat"] as string ?? "",
                At = r["Data"] == null ? DateTime.MinValue : Convert.ToDateTime(r["Data"], CultureInfo.InvariantCulture),
                Folder = r["Folder"] as string,
                Recipients = ((r["DoKogo"] as string) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
            }).ToList();
        }

        /// <summary>Lekki odczyt stanu maili po id wiadomości (folder konta: Wysłane / Zaplanowane / Szkice). Nieznane id = stan "none".</summary>
        public async Task<List<KadryMaileStateItem>> ReadStatesAsync(string officeDatabase, IEnumerable<int> messageIds, CancellationToken ct)
        {
            if (!IsValidDatabaseName(officeDatabase)) throw new InvalidOperationException("Niepoprawna nazwa bazy biura.");
            List<int> ids = messageIds.Where(i => i > 0).Distinct().ToList();
            var states = ids.ToDictionary(i => i, i => new KadryMaileStateItem { MessageId = i });
            if (ids.Count > 0)
            {
                await using SqlConnection office = await GratyfikantReadOnlyAccess.OpenReadOnlyConnectionAsync(officeDatabase, AppName, ReadWhat, ConfigurationError, ct);
                string placeholders = string.Join(", ", ids.Select((_, i) => "@i" + i));
                string sql = @"SELECT w.Id, COALESCE(w.DataWyslania, w.DataOdebrania) AS Data, f.Nazwa AS Folder
                    FROM ModelDanychContainer.WiadomosciPocztowe w
                    LEFT JOIN ModelDanychContainer.KopieWiadomosciPocztowych k ON k.WiadomoscId = w.Id
                    LEFT JOIN ModelDanychContainer.FolderyPocztowe f ON f.Id = k.FolderId
                    WHERE w.Id IN (" + placeholders + ")";
                var rows = await QueryAsync(office, sql, p =>
                {
                    for (int i = 0; i < ids.Count; i++) p.Add("@i" + i, System.Data.SqlDbType.Int).Value = ids[i];
                }, ct);
                foreach (var r in rows)
                {
                    int id = Convert.ToInt32(r["Id"], CultureInfo.InvariantCulture);
                    string state = KadryMaileLogic.StateFromFolder(r["Folder"] as string);
                    var item = states[id];
                    // Kilka kopii: wygrywa stan najdalej zaawansowany (Wysłane > Zaplanowane > Szkice > inny).
                    if (Rank(state) >= Rank(item.State))
                    {
                        item.State = state;
                        item.SentAt = state == KadryMailState.Sent && r["Data"] != null
                            ? Convert.ToDateTime(r["Data"], CultureInfo.InvariantCulture).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)
                            : null;
                    }
                }
            }
            return states.Values.ToList();
        }

        private static int Rank(string state) => state switch
        {
            KadryMailState.Sent => 4, KadryMailState.Scheduled => 3, KadryMailState.Draft => 2, KadryMailState.Other => 1, _ => 0,
        };

        private static string Utf8(object value) => value is byte[] b ? Encoding.UTF8.GetString(b).TrimStart('﻿') : null;

        private static async Task<List<Dictionary<string, object>>> QueryAsync(
            SqlConnection connection, string sql, Action<SqlParameterCollection> parameters, CancellationToken ct)
        {
            string trimmed = sql.Trim();
            if (!trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) || ForbiddenSqlRegex.IsMatch(trimmed))
            {
                throw new InvalidOperationException("Odrzucono zapytanie: dozwolone są wyłącznie pojedyncze SELECT-y.");
            }

            await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
            parameters?.Invoke(command.Parameters);
            await using var reader = await command.ExecuteReaderAsync(ct);
            var rows = new List<Dictionary<string, object>>();
            while (await reader.ReadAsync(ct))
            {
                var row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < reader.FieldCount; i++) row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                rows.Add(row);
            }
            return rows;
        }
    }
}
