using Microsoft.Data.SqlClient;
using NexoBridge.Models;
using Serilog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace NexoBridge.Services
{
    /// <summary>Brak DB_SERVER / DB_READ_USER / DB_READ_PASS albo konto odczytu ma uprawnienia administratora -
    /// endpoint zwraca 503 z komunikatem. Nie ma cofania do DB_USER.</summary>
    public class KzmConfigurationException : Exception
    {
        public KzmConfigurationException(string message) : base(message) { }
    }

    /// <summary>Baza nie istnieje albo nazwa jest niepoprawna - wpis tej bazy dostaje status FAILED.</summary>
    public class KzmNotFoundException : Exception
    {
        public KzmNotFoundException(string message) : base(message) { }
    }

    /// <summary>
    /// "Kontrola zamknięcia miesiąca": odczyt stanu deklaracji klientów bezpośrednio SQL-em z baz Nexo (Nexo_*) za miesiąc.
    /// WYŁĄCZNIE SELECT, konto DB_READ_USER / DB_READ_PASS, ApplicationIntent=ReadOnly, bez Sfery - żadnych zapisów w Nexo.
    /// Zapytania przeniesione z prototypu NexoBridgeKonsola (Program.KontrolaZamkniecia.cs, --kzm), sprawdzonego 04.12.2026
    /// na 206 bazach. Most tylko zbiera fakty; reguły (co jest wymagane i czy zrobione) liczy panel.
    ///
    /// Co czyta (miesiąc M = [start, end)), wszystko w ModelDanychContainer.*:
    ///   Deklaracje         - kończące się w M (Okres_DataKoncowa), okres do 3 miesięcy: V7M/V7K, VAT-UE, zaliczki PIT/CIT, kadrowe;
    ///   JednolitePlikiKontrolne - pliki JPK z DataOd = start (StatusWysylki 200 = UPO; V7M w Deklaracje nie ma wysyłki);
    ///   PolaDeklaracji i miesięczna ewidencja JPK - transakcje do VAT-UE z V7M, V7K i WNT z VAT-8;
    ///   Wspolnicy (Aktywny) + OkresyRozliczenPIT - ostatni okres z Poczatek &lt; end: forma opodatkowania i metoda zaliczek;
    ///   OkresyRozliczenVAT - Metoda ostatniego okresu (4 = kwartalna - obserwacja 04.12, do potwierdzenia);
    ///   Firmy              - MojaFirma_FormaPrawna własnej firmy (1 = osoba fizyczna, 0 = pozostałe; obserwacja 04.12 na bazach klientów).
    /// Do logów trafiają wyłącznie baza, liczby i czasy.
    /// </summary>
    public class KzmSqlService
    {
        public const int MaxClientDatabases = 400;
        private const int CommandTimeoutSeconds = 120;
        private const string NexoDatabasePrefix = GratyfikantReadOnlyAccess.NexoDatabasePrefix;
        private const string ReadWhat = "kontroli zamknięcia miesiąca";

        // Numery pól z transakcjami wykazywanymi w VAT-UE: 12 świadczone usługi art. 100, 21 WDT, 23 WNT.
        private static readonly string[] EuFieldNumbers = { "12", "21", "23" };
        private static readonly string[] JpkEuFieldNames = EuFieldNumbers.Select(n => "K_" + n).ToArray();

        private const string VatSql = @"
            SELECT TOP 1 Metoda
            FROM ModelDanychContainer.OkresyRozliczenVAT
            WHERE Poczatek IS NULL OR Poczatek < @end
            ORDER BY CASE WHEN Poczatek IS NULL THEN 0 ELSE 1 END DESC, Poczatek DESC";

        private const string DeclarationsSql = @"
            SELECT d.Id, d.Nazwa, d.WersjaRobocza, d.Korekta, d.StatusWysylki, d.DataWysylki, d.KwotaZobowiazania,
                   COALESCE(o.Podmiot_Id, d.Podmiot_Id) AS Podatnik_Id,
                   d.Okres_DataPoczatkowa, d.Okres_DataKoncowa, d.DataWystawienia
            FROM ModelDanychContainer.Deklaracje d
            LEFT JOIN ModelDanychContainer.Deklaracje o ON o.Id = d.DeklaracjaPierwotna_Id
            WHERE d.Okres_DataKoncowa >= @start AND d.Okres_DataKoncowa < @end
              AND DATEDIFF(month, d.Okres_DataPoczatkowa, d.Okres_DataKoncowa) <= 2
            ORDER BY d.Nazwa, d.Id";

        private const string JpkSql = @"
            SELECT Rodzaj, Korekta, StatusWysylki, DataWysylki
            FROM ModelDanychContainer.JednolitePlikiKontrolne
            WHERE DataOd = @start
            ORDER BY Id";

        private const string EuFieldsSql = @"
            SELECT p.Numer, p.Wartosc
            FROM ModelDanychContainer.PolaDeklaracji p
            WHERE p.Deklaracja_Id = @id AND p.Numer IN ('12', '21', '23')";

        private const string Vat8WntSql = @"
            SELECT p.Wartosc
            FROM ModelDanychContainer.PolaDeklaracji p
            WHERE p.Deklaracja_Id = @id AND p.Numer = '10'";

        private const string JpkMonthlyXmlSql = @"
            SELECT TOP (8) Xml
            FROM ModelDanychContainer.JednolitePlikiKontrolne
            WHERE DataOd = @start AND Rodzaj IN (10, 11)
              AND DATALENGTH(Xml) BETWEEN 1 AND 16777216
            ORDER BY Id DESC";

        private const string PitSql = @"
            SELECT x.FormaOpodatkowania, x.MetodaOplacaniaZaliczek, x.Podatnik_Id
            FROM (SELECT o.FormaOpodatkowania, o.MetodaOplacaniaZaliczek, a.Podmiot_Id AS Podatnik_Id,
                         ROW_NUMBER() OVER (PARTITION BY o.Wspolnik_Id ORDER BY o.Poczatek DESC) AS rn
                  FROM ModelDanychContainer.OkresyRozliczenPIT o
                  JOIN ModelDanychContainer.Wspolnicy w ON w.Id = o.Wspolnik_Id
                  LEFT JOIN ModelDanychContainer.Osoby a ON a.Id = w.Osoba_Id
                  WHERE w.Aktywny = 1 AND (o.Poczatek IS NULL OR o.Poczatek < @end)) x
            WHERE x.rn = 1";

        // Forma prawna własnej firmy: wiersz Firmy z wartością (pozostałe wiersze to kontrahenci z NULL). 1 = osoba fizyczna, 0 = pozostałe.
        private const string LegalFormSql = @"
            SELECT TOP 1 MojaFirma_FormaPrawna
            FROM ModelDanychContainer.Firmy
            WHERE MojaFirma_FormaPrawna IS NOT NULL";

        // Zaliczki CIT ("Zaliczka miesięczna CIT") i CIT-8E ("Podatek CIT-8E do 20. dnia kolejnego miesiąca") z 12 miesięcy przed M:
        // wszystkie razem (Cnt) i same CIT-8E (Cnt8E) - panel odróżnia po nich spółki na estońskim CIT.
        private const string CitHistorySql = @"
            SELECT COUNT(*) AS Cnt, COALESCE(SUM(CASE WHEN d.Nazwa LIKE '%CIT-8E%' THEN 1 ELSE 0 END), 0) AS Cnt8E
            FROM ModelDanychContainer.Deklaracje d
            WHERE d.Okres_DataKoncowa >= DATEADD(month, -12, @start) AND d.Okres_DataKoncowa < @start
              AND DATEDIFF(month, d.Okres_DataPoczatkowa, d.Okres_DataKoncowa) <= 2
              AND (LOWER(LTRIM(RTRIM(d.Nazwa))) = N'zaliczka miesięczna cit' OR d.Nazwa LIKE '%CIT-8E%')";

        private static readonly Regex ForbiddenSqlRegex = new(
            @"\b(INSERT|UPDATE|DELETE|MERGE|EXEC|EXECUTE|DROP|ALTER|CREATE|TRUNCATE|GRANT|REVOKE|INTO|DBCC|BACKUP|RESTORE|SHUTDOWN|KILL)\b|;",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool IsValidDatabaseName(string databaseName) => GratyfikantReadOnlyAccess.IsValidDatabaseName(databaseName);

        /// <summary>Stan deklaracji każdej z podanych baz za miesiąc. Błąd jednej bazy daje FAILED dla niej i nie przerywa pozostałych;
        /// błąd konfiguracji konta odczytu przerywa całość (KzmConfigurationException).</summary>
        public async Task<KzmReadResponse> ReadAsync(
            int year, int month, IReadOnlyList<KadryClientDatabase> databases, CancellationToken cancellationToken)
        {
            var response = new KzmReadResponse { PeriodYear = year, PeriodMonth = month };
            DateTime start = new(year, month, 1);
            GratyfikantReadOnlyAccess.GetCredentials(ConfigurationError, out string server, out string user, out string password);

            await using var master = new SqlConnection(BuildConnectionString(server, user, password, "master"));
            await master.OpenAsync(cancellationToken);
            await GratyfikantReadOnlyAccess.EnsureReadOnlyLoginAsync(master, user, ReadWhat, ConfigurationError, cancellationToken);

            foreach (var client in databases)
            {
                var item = new KzmClientResult { Nip = client?.Nip, DatabaseName = client?.DatabaseName };
                // Nazwa z żądania trafia do logu dopiero po walidacji.
                string logDatabase = IsValidDatabaseName(client?.DatabaseName) ? client.DatabaseName.Trim() : "(niepoprawna nazwa)";
                response.Items.Add(item);
                var watch = Stopwatch.StartNew();
                try
                {
                    if (!IsValidDatabaseName(client?.DatabaseName))
                    {
                        throw new KzmNotFoundException($"Niepoprawna nazwa bazy (oczekiwano technicznej nazwy zaczynającej się od '{NexoDatabasePrefix}').");
                    }

                    string canonical = await GratyfikantReadOnlyAccess.ResolveDatabaseAsync(master, client.DatabaseName.Trim(), cancellationToken);
                    if (canonical == null)
                    {
                        throw new KzmNotFoundException("Baza nie istnieje na serwerze albo nie jest dostępna.");
                    }

                    await using var connection = new SqlConnection(BuildConnectionString(server, user, password, canonical));
                    await connection.OpenAsync(cancellationToken);
                    await FillAsync(connection, start, item, cancellationToken);
                    item.Status = KzmStatus.Ok;
                    Log.Information(
                        "Odczyt KZM (Baza: {Database}, Okres: {Period}): deklaracji {Declarations}, plików JPK {Jpk}, {ElapsedMs} ms",
                        canonical, $"{year}-{month:00}", item.Declarations.Count, item.JpkFiles.Count, watch.ElapsedMilliseconds);
                }
                catch (KzmConfigurationException)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (KzmNotFoundException ex)
                {
                    MarkFailed(item, ex.Message);
                    Log.Warning("Odczyt KZM nie powiódł się (Baza: {Database}, Okres: {Period}): {Message}", logDatabase, $"{year}-{month:00}", ex.Message);
                }
                catch (Exception ex)
                {
                    // Do odpowiedzi tylko stały tekst (+ numer SQL); pełny komunikat wyłącznie w logu serwera.
                    MarkFailed(item, ex.GetBaseException() is SqlException sql
                        ? $"Błąd bazy danych podczas odczytu deklaracji (SQL {sql.Number})."
                        : "Nie udało się odczytać deklaracji z tej bazy (szczegóły w logu serwera).");
                    Log.Warning(ex, "Odczyt KZM nie powiódł się (Baza: {Database}, Okres: {Period}): {Message}",
                        logDatabase, $"{year}-{month:00}", ex.GetBaseException().Message);
                }
            }

            return response;
        }

        private static void MarkFailed(KzmClientResult item, string error)
        {
            item.Status = KzmStatus.Failed;
            item.Error = error;
            item.VatMethod = null;
            item.LegalFormCode = null;
            item.Declarations = new();
            item.JpkFiles = new();
            item.EuFields = null;
            item.EuFieldsSource = null;
            item.PitForms = new();
            item.CitDeclarationsPrevious12Months = 0;
            item.Cit8eDeclarationsPrevious12Months = 0;
        }

        private static async Task FillAsync(SqlConnection connection, DateTime start, KzmClientResult item, CancellationToken cancellationToken)
        {
            DateTime end = start.AddMonths(1);
            Action<SqlParameterCollection> period = p =>
            {
                p.Add("@start", System.Data.SqlDbType.DateTime2).Value = start;
                p.Add("@end", System.Data.SqlDbType.DateTime2).Value = end;
            };

            var vat = await QueryAsync(connection, VatSql, period, cancellationToken);
            item.VatMethod = vat.Count > 0 ? Int(vat[0]["Metoda"]) : null;

            var legalForm = await QueryAsync(connection, LegalFormSql, null, cancellationToken);
            item.LegalFormCode = legalForm.Count > 0 ? Int(legalForm[0]["MojaFirma_FormaPrawna"]) : null;

            var declarationRows = await QueryAsync(connection, DeclarationsSql, period, cancellationToken);
            item.Declarations = declarationRows.Select(ToDeclaration).ToList();

            var jpkRows = await QueryAsync(connection, JpkSql, period, cancellationToken);
            item.JpkFiles = jpkRows.Select(r => new KzmJpkFile
            {
                Kind = Int(r["Rodzaj"]),
                IsCorrection = Bool(r["Korekta"]),
                SendStatus = Int(r["StatusWysylki"]),
                SentAt = DateTimeText(Date(r["DataWysylki"])),
            }).ToList();

            await FillEuFieldsAsync(connection, start, period, item, cancellationToken);

            var pitRows = await QueryAsync(connection, PitSql, period, cancellationToken);
            item.PitForms = pitRows.Select(r => new KzmPitForm
            {
                Form = Int(r["FormaOpodatkowania"]) ?? 0,
                Quarterly = Int(r["MetodaOplacaniaZaliczek"]) == 1,
                TaxpayerId = Int(r["Podatnik_Id"]),
            }).ToList();

            var cit = await QueryAsync(connection, CitHistorySql, period, cancellationToken);
            item.CitDeclarationsPrevious12Months = cit.Count > 0 ? Int(cit[0]["Cnt"]) ?? 0 : 0;
            item.Cit8eDeclarationsPrevious12Months = cit.Count > 0 ? Int(cit[0]["Cnt8E"]) ?? 0 : 0;
        }

        private static async Task FillEuFieldsAsync(
            SqlConnection connection, DateTime month, Action<SqlParameterCollection> period,
            KzmClientResult item, CancellationToken cancellationToken)
        {
            bool quarterly = item.VatMethod == 4 || item.Declarations.Any(d => d.Name == "V7K");
            var v7m = quarterly ? null : LatestDeclaration(item.Declarations, "V7M");
            if (v7m != null)
            {
                var fields = await QueryAsync(connection, EuFieldsSql, p => AddDeclarationId(p, v7m.Id), cancellationToken);
                item.EuFields = BuildEuFields(fields.Select(r => (Str(r["Numer"]), Str(r["Wartosc"]))));
                item.EuFieldsSource = "v7m";
                return;
            }

            if (item.JpkFiles.Any(file => file.Kind is 10 or 11))
            {
                var files = await QueryAsync(connection, JpkMonthlyXmlSql, period, cancellationToken);
                foreach (var file in files)
                {
                    if (file["Xml"] is not byte[] xml) continue;
                    var fields = ReadMonthlyJpkEuFields(xml, month);
                    if (fields == null) continue;
                    item.EuFields = fields;
                    item.EuFieldsSource = "jpk";
                    return;
                }
            }

            var vat8 = LatestDeclaration(item.Declarations, "VAT-8");
            if (vat8 != null)
            {
                var fields = await QueryAsync(connection, Vat8WntSql, p => AddDeclarationId(p, vat8.Id), cancellationToken);
                // VAT-8 może potwierdzić WNT, ale pusta poz. 10 nie wyklucza np. usług świadczonych w UE.
                decimal wnt = fields.Select(r => ParseAmount(Str(r["Wartosc"]))).FirstOrDefault(value => value != 0m);
                if (wnt != 0m)
                {
                    item.EuFields = BuildEuFields(new[] { ("23", wnt.ToString(CultureInfo.InvariantCulture)) });
                    item.EuFieldsSource = "vat8";
                }
            }
        }

        private static KzmDeclaration LatestDeclaration(List<KzmDeclaration> declarations, string name)
        {
            var matching = declarations.Where(d => d.Name == name);
            return matching.LastOrDefault(d => !d.IsDraft) ?? matching.LastOrDefault();
        }

        private static void AddDeclarationId(SqlParameterCollection parameters, int id) =>
            parameters.Add("@id", System.Data.SqlDbType.Int).Value = id;

        /// <summary>JPK_V7K ma miesięczną ewidencję nawet gdy jego część deklaracyjna sumuje kwartał.</summary>
        public static List<KzmEuField> ReadMonthlyJpkEuFields(byte[] xml, DateTime month)
        {
            if (xml == null || xml.Length == 0) return null;
            try
            {
                using var buffer = new MemoryStream(xml, writable: false);
                using var compressed = xml.Length >= 2 && xml[0] == 0x1f && xml[1] == 0x8b
                    ? new GZipStream(buffer, CompressionMode.Decompress)
                    : null;
                using var reader = XmlReader.Create((Stream)compressed ?? buffer, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = 32 * 1024 * 1024,
                });
                var root = XDocument.Load(reader).Root;
                if (root == null || root.Name.LocalName != "JPK") return null;
                var ns = root.Name.Namespace;
                var header = root.Element(ns + "Naglowek");
                var records = root.Element(ns + "Ewidencja");
                if ((int?)header?.Element(ns + "Rok") != month.Year ||
                    (int?)header?.Element(ns + "Miesiac") != month.Month ||
                    records?.Element(ns + "SprzedazCtrl") == null ||
                    records.Element(ns + "ZakupCtrl") == null)
                {
                    return null;
                }

                // WNT (K_23) pokazuje się w części podatku należnego, czyli w SprzedazWiersz.
                // Każdy zapis sprawdzamy osobno, żeby transakcje o przeciwstawnych kwotach nie znikały po zsumowaniu.
                var present = records.Elements(ns + "SprzedazWiersz")
                    .Elements()
                    .Where(e => e.Name.Namespace == ns && JpkEuFieldNames.Contains(e.Name.LocalName) && ParseAmount(e.Value) != 0m)
                    .Select(e => e.Name.LocalName.Substring(2))
                    .ToHashSet();
                return EuFieldNumbers.Select(n => new KzmEuField { Number = n, Value = present.Contains(n) ? 1m : 0m }).ToList();
            }
            catch (Exception ex) when (ex is XmlException or InvalidDataException or FormatException or OverflowException)
            {
                return null;
            }
        }

        private static KzmDeclaration ToDeclaration(Dictionary<string, object> row) => new()
        {
            Id = Int(row["Id"]) ?? 0,
            Name = Str(row["Nazwa"]) ?? "",
            IsDraft = Bool(row["WersjaRobocza"]),
            IsCorrection = Bool(row["Korekta"]),
            TaxpayerId = Int(row["Podatnik_Id"]),
            SendStatus = Int(row["StatusWysylki"]),
            SentAt = DateTimeText(Date(row["DataWysylki"])),
            IssuedAt = DateTimeText(Date(row["DataWystawienia"])),
            Amount = Dec(row["KwotaZobowiazania"]),
            PeriodFrom = DateText(Date(row["Okres_DataPoczatkowa"])),
            PeriodTo = DateText(Date(row["Okres_DataKoncowa"])),
        };

        /// <summary>Pola VAT-UE (12, 21, 23) występują w wyniku najwyżej raz, brakujące pole = 0.
        /// Wartość to tekst z przecinkiem (np. "1 234,50"); nieczytelna wartość liczy się jako 0.</summary>
        public static List<KzmEuField> BuildEuFields(IEnumerable<(string Number, string Value)> rows)
        {
            var byNumber = new Dictionary<string, decimal>();
            foreach (var (number, value) in rows)
            {
                if (number != null && EuFieldNumbers.Contains(number))
                {
                    byNumber[number] = ParseAmount(value);
                }
            }
            return EuFieldNumbers
                .Select(n => new KzmEuField { Number = n, Value = byNumber.TryGetValue(n, out decimal v) ? v : 0m })
                .ToList();
        }

        /// <summary>Kwota z tekstu pola deklaracji: spacje (także niełamliwe) usuwane, przecinek jako separator dziesiętny. Pusty lub nieczytelny tekst = 0.</summary>
        public static decimal ParseAmount(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return 0m;
            string text = value.Trim().Replace(" ", "").Replace(" ", "").Replace(',', '.');
            return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal d) ? d : 0m;
        }

        // ------------------------------------------------------------------------------------------------
        // Połączenie i zapytania (tylko SELECT)
        // ------------------------------------------------------------------------------------------------

        private static Exception ConfigurationError(string message) => new KzmConfigurationException(message);

        private static string BuildConnectionString(string server, string user, string password, string database) =>
            GratyfikantReadOnlyAccess.BuildConnectionString(server, user, password, database, "NexoBridge-Kzm");

        private static async Task<List<Dictionary<string, object>>> QueryAsync(
            SqlConnection connection, string sql, Action<SqlParameterCollection> parameters, CancellationToken cancellationToken)
        {
            string trimmed = (sql ?? string.Empty).Trim();
            if (!trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) || ForbiddenSqlRegex.IsMatch(trimmed))
            {
                throw new InvalidOperationException("Odrzucono zapytanie: dozwolone są wyłącznie pojedyncze SELECT-y.");
            }

            await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
            parameters?.Invoke(command.Parameters);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var rows = new List<Dictionary<string, object>>();
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                }
                rows.Add(row);
            }
            return rows;
        }

        private static string Str(object value)
        {
            string s = value switch { null => null, string str => str.Trim(), _ => Convert.ToString(value, CultureInfo.InvariantCulture) };
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }

        private static int? Int(object value) => value == null ? null : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        private static decimal? Dec(object value) => value == null ? null : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        private static DateTime? Date(object value) => value == null ? null : Convert.ToDateTime(value, CultureInfo.InvariantCulture);
        private static bool Bool(object value) => value != null && Convert.ToBoolean(value, CultureInfo.InvariantCulture);
        private static string DateText(DateTime? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        private static string DateTimeText(DateTime? value) => value?.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
    }
}
