using Microsoft.Data.SqlClient;
using NexoBridge.Models;
using Serilog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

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
    ///   PolaDeklaracji     - pola 12, 21, 23, 29 V7M miesiąca (transakcje unijne);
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

        // Numery pól V7M z transakcjami unijnymi: 12 usługi art. 100, 21 WDT, 23 WNT, 29 import usług art. 28b od podatników UE.
        private static readonly string[] EuFieldNumbers = { "12", "21", "23", "29" };

        private const string VatSql = @"
            SELECT TOP 1 Metoda
            FROM ModelDanychContainer.OkresyRozliczenVAT
            WHERE Poczatek IS NULL OR Poczatek < @end
            ORDER BY CASE WHEN Poczatek IS NULL THEN 0 ELSE 1 END DESC, Poczatek DESC";

        private const string DeclarationsSql = @"
            SELECT d.Id, d.Nazwa, d.WersjaRobocza, d.Korekta, d.StatusWysylki, d.DataWysylki, d.KwotaZobowiazania,
                   d.Okres_DataPoczatkowa, d.Okres_DataKoncowa, d.DataWystawienia
            FROM ModelDanychContainer.Deklaracje d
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
            WHERE p.Deklaracja_Id = @id AND p.Numer IN ('12', '21', '23', '29')";

        private const string PitSql = @"
            SELECT x.FormaOpodatkowania, x.MetodaOplacaniaZaliczek
            FROM (SELECT o.FormaOpodatkowania, o.MetodaOplacaniaZaliczek,
                         ROW_NUMBER() OVER (PARTITION BY o.Wspolnik_Id ORDER BY o.Poczatek DESC) AS rn
                  FROM ModelDanychContainer.OkresyRozliczenPIT o
                  JOIN ModelDanychContainer.Wspolnicy w ON w.Id = o.Wspolnik_Id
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
              AND (d.Nazwa LIKE 'Zaliczka%CIT%' OR d.Nazwa LIKE '%CIT-8E%')";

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

            // Pola unijne tylko z V7M (V7K nie ma danych miesięcznych). Przy kilku V7M: ostatnia niebędąca wersją roboczą, inaczej ostatnia.
            var v7m = item.Declarations.Where(d => d.Name == "V7M").ToList();
            if (v7m.Count > 0)
            {
                var chosen = v7m.LastOrDefault(d => !d.IsDraft) ?? v7m.Last();
                var fieldRows = await QueryAsync(connection, EuFieldsSql, p => p.Add("@id", System.Data.SqlDbType.Int).Value = chosen.Id, cancellationToken);
                item.EuFields = BuildEuFields(fieldRows.Select(r => (Str(r["Numer"]), Str(r["Wartosc"]))));
            }

            var pitRows = await QueryAsync(connection, PitSql, period, cancellationToken);
            item.PitForms = pitRows.Select(r => new KzmPitForm
            {
                Form = Int(r["FormaOpodatkowania"]) ?? 0,
                Quarterly = Int(r["MetodaOplacaniaZaliczek"]) == 1,
            }).ToList();

            var cit = await QueryAsync(connection, CitHistorySql, period, cancellationToken);
            item.CitDeclarationsPrevious12Months = cit.Count > 0 ? Int(cit[0]["Cnt"]) ?? 0 : 0;
            item.Cit8eDeclarationsPrevious12Months = cit.Count > 0 ? Int(cit[0]["Cnt8E"]) ?? 0 : 0;
        }

        private static KzmDeclaration ToDeclaration(Dictionary<string, object> row) => new()
        {
            Id = Int(row["Id"]) ?? 0,
            Name = Str(row["Nazwa"]) ?? "",
            IsDraft = Bool(row["WersjaRobocza"]),
            IsCorrection = Bool(row["Korekta"]),
            SendStatus = Int(row["StatusWysylki"]),
            SentAt = DateTimeText(Date(row["DataWysylki"])),
            IssuedAt = DateTimeText(Date(row["DataWystawienia"])),
            Amount = Dec(row["KwotaZobowiazania"]),
            PeriodFrom = DateText(Date(row["Okres_DataPoczatkowa"])),
            PeriodTo = DateText(Date(row["Okres_DataKoncowa"])),
        };

        /// <summary>Pola unijne V7M: każde z czterech pól (12, 21, 23, 29) występuje w wyniku najwyżej raz, brakujące pole = 0.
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
