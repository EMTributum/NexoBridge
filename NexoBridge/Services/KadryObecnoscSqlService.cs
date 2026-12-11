using Microsoft.Data.SqlClient;
using NexoBridge.Models;
using Serilog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace NexoBridge.Services
{
    /// <summary>
    /// Tablica kadr: czy kadry mają pracę w firmie w miesiącu M (robią w niej listy płac). Odczyt bezpośrednio SQL-em z baz Nexo (Nexo_*), WYŁĄCZNIE SELECT,
    /// konto DB_READ_USER / DB_READ_PASS, ApplicationIntent=ReadOnly, bez Sfery. Zapytania sprawdzone 10.12.2026 w NexoBridgeKonsola
    /// (--km-sql, --find-tables, --describe-table; przegląd 206 baz za 11.2026). Most zbiera same liczby, regułę liczy panel.
    /// Liczą się do członkostwa na tablicy:
    ///   payrollCurrent / payrollPrevious - listy płac (ListyWynagrodzen.Miesiac) za M / M-1 (jak KadryDeklaracjeSql),
    ///   pitCurrent / pitPrevious - Deklaracje "Zaliczka miesięczna od wypłat" (WersjaRobocza = 0) z okresem zaczynającym się w M / M-1,
    ///   contractsStartedCurrent / contractsStartedPrevious - osoby z umową główną (bez aneksów) typu 1 (o pracę) albo 2 (cywilnoprawna),
    ///     która ZACZYNA SIĘ w M / M-1 (nowa firma przed pierwszym naliczeniem).
    /// Tylko informacyjnie (bez wpływu na członkostwo):
    ///   zusCurrent / zusPrevious - DeklaracjeZUS (RodzajDeklaracji = 1) z niezerową sumą DeklaracjeDRA za M / M-1,
    ///   contractPersons          - osoby z UmowyPracownicze (Typ 1 albo 2) obowiązującą w M,
    ///   ownerInsurances          - osoby, których najnowszy wpis UbezpieczeniaWlascicielskieZus ważny przed końcem M nie ma zawieszenia działalności.
    /// Do logów trafiają wyłącznie baza, liczby i czasy.
    /// </summary>
    public class KadryObecnoscSqlService
    {
        public const int MaxClientDatabases = 400;
        private const int CommandTimeoutSeconds = 120;
        private const string ReadWhat = "obecności kadr na tablicy";
        private const string ApplicationName = "NexoBridge-KadryObecnosc";

        // Suma DRA = społeczne + zdrowotne + FP/FGŚP + FEP. Deklaracja bez wierszy DRA ma sumę NULL i się nie liczy.
        private const string ZusSql = @"
            SELECT COUNT(*) AS Cnt
            FROM (SELECT z.Id, SUM(d.KwotaSpoleczne + d.KwotaZdrowotne + d.KwotaFPiFGSP + ISNULL(d.KwotaFEP, 0)) AS Wartosc
                  FROM ModelDanychContainer.DeklaracjeZUS z
                  LEFT JOIN ModelDanychContainer.DeklaracjeDRA d ON d.DeklaracjaZUS_Id = z.Id
                  WHERE z.Miesiac = @m AND z.RodzajDeklaracji = 1
                  GROUP BY z.Id) q
            WHERE q.Wartosc <> 0";

        private const string PitSql = @"
            SELECT COUNT(*) AS Cnt
            FROM ModelDanychContainer.Deklaracje d
            WHERE d.Nazwa LIKE 'Zaliczka miesi%od wyp%' AND d.Okres_DataPoczatkowa = @m AND d.WersjaRobocza = 0";

        private const string ContractsSql = @"
            SELECT COUNT(DISTINCT u.Pracownik_Id) AS Cnt
            FROM ModelDanychContainer.UmowyPracownicze u
            WHERE u.Typ IN (1, 2)
              AND u.PierwszyDzienObowiazywania < @end
              AND (u.OstatniDzienObowiazywania IS NULL OR u.OstatniDzienObowiazywania >= @m)";

        // Lista płac lub rachunków (cokolwiek w ListyWynagrodzen) za miesiąc - tak samo jak w KadryDeklaracjeSql.
        private const string PayrollSql = @"
            SELECT COUNT(*) AS Cnt
            FROM ModelDanychContainer.ListyWynagrodzen
            WHERE Miesiac >= @m AND Miesiac < @end";

        // Nowa umowa: główna (bez aneksów - te mają UmowaGlowna_Id), o pracę (1) albo cywilnoprawna (2), pierwszy dzień obowiązywania w miesiącu.
        private const string ContractsStartedSql = @"
            SELECT COUNT(DISTINCT u.Pracownik_Id) AS Cnt
            FROM ModelDanychContainer.UmowyPracownicze u
            LEFT JOIN ModelDanychContainer.UmowyPracownicze_UmowaPracowniczaGr g ON g.Id = u.Id
            WHERE u.Typ IN (1, 2) AND g.UmowaGlowna_Id IS NULL
              AND u.PierwszyDzienObowiazywania >= @m AND u.PierwszyDzienObowiazywania < @end";

        private const string OwnerInsuranceSql = @"
            SELECT COUNT(*) AS Cnt
            FROM (SELECT x.ZawieszenieDzialalnosci,
                         ROW_NUMBER() OVER (PARTITION BY x.Osoba_Id ORDER BY x.WazneOd DESC, x.Id DESC) AS rn
                  FROM ModelDanychContainer.UbezpieczeniaWlascicielskieZus x
                  WHERE x.WazneOd < @end) y
            WHERE y.rn = 1 AND y.ZawieszenieDzialalnosci = 0";

        private static readonly Regex ForbiddenSqlRegex = new(
            @"\b(INSERT|UPDATE|DELETE|MERGE|EXEC|EXECUTE|DROP|ALTER|CREATE|TRUNCATE|GRANT|REVOKE|INTO|DBCC|BACKUP|RESTORE|SHUTDOWN|KILL)\b|;",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool IsValidDatabaseName(string databaseName) => GratyfikantReadOnlyAccess.IsValidDatabaseName(databaseName);

        /// <summary>Odczyt wszystkich baz: duplikaty nazw (bez rozróżniania wielkości liter) liczą się raz, a błąd jednej bazy daje FAILED
        /// tylko dla niej. Błąd konfiguracji konta odczytu (<see cref="KzmConfigurationException"/>) i anulowanie przerywają całość.</summary>
        public async Task<KadryObecnoscResponse> ReadAsync(
            int year, int month, IReadOnlyList<KadryClientDatabase> databases, CancellationToken cancellationToken)
        {
            DateTime start = new(year, month, 1);
            GratyfikantReadOnlyAccess.GetCredentials(ConfigurationError, out string server, out string user, out string password);

            await using var master = new SqlConnection(GratyfikantReadOnlyAccess.BuildConnectionString(server, user, password, "master", ApplicationName));
            await master.OpenAsync(cancellationToken);
            await GratyfikantReadOnlyAccess.EnsureReadOnlyLoginAsync(master, user, ReadWhat, ConfigurationError, cancellationToken);

            return await CollectAsync(year, month, databases, async (client, ct) =>
            {
                string canonical = await GratyfikantReadOnlyAccess.ResolveDatabaseAsync(master, client.DatabaseName.Trim(), ct);
                if (canonical == null)
                {
                    throw new KzmNotFoundException("Baza nie istnieje na serwerze albo nie jest dostępna.");
                }

                await using var connection = new SqlConnection(GratyfikantReadOnlyAccess.BuildConnectionString(server, user, password, canonical, ApplicationName));
                await connection.OpenAsync(ct);
                return await ReadDatabaseAsync(connection, start, ct);
            }, cancellationToken);
        }

        /// <summary>Pętla po bazach z obsługą błędów per baza (bez SQL - testowalna z udawanym odczytem jednej bazy).</summary>
        public static async Task<KadryObecnoscResponse> CollectAsync(
            int year, int month, IReadOnlyList<KadryClientDatabase> databases,
            Func<KadryClientDatabase, CancellationToken, Task<KadryObecnoscItem>> readOne, CancellationToken cancellationToken)
        {
            var response = new KadryObecnoscResponse { PeriodYear = year, PeriodMonth = month };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var client in databases ?? Array.Empty<KadryClientDatabase>())
            {
                string name = client?.DatabaseName?.Trim() ?? string.Empty;
                bool valid = IsValidDatabaseName(name);
                if (valid && !seen.Add(name))
                {
                    continue;
                }

                var item = new KadryObecnoscItem { Nip = client?.Nip, DatabaseName = client?.DatabaseName };
                response.Items.Add(item);
                // Nazwa z żądania trafia do logu dopiero po walidacji.
                string logDatabase = valid ? name : "(niepoprawna nazwa)";
                string period = $"{year}-{month:00}";
                var watch = Stopwatch.StartNew();
                try
                {
                    if (!valid)
                    {
                        throw new KzmNotFoundException($"Niepoprawna nazwa bazy (oczekiwano technicznej nazwy zaczynającej się od '{GratyfikantReadOnlyAccess.NexoDatabasePrefix}').");
                    }

                    var counts = await readOne(client, cancellationToken);
                    item.ZusCurrent = counts.ZusCurrent;
                    item.ZusPrevious = counts.ZusPrevious;
                    item.PitCurrent = counts.PitCurrent;
                    item.PitPrevious = counts.PitPrevious;
                    item.ContractPersons = counts.ContractPersons;
                    item.OwnerInsurances = counts.OwnerInsurances;
                    item.PayrollCurrent = counts.PayrollCurrent;
                    item.PayrollPrevious = counts.PayrollPrevious;
                    item.ContractsStartedCurrent = counts.ContractsStartedCurrent;
                    item.ContractsStartedPrevious = counts.ContractsStartedPrevious;
                    item.Status = KadryObecnoscStatus.Ok;
                    Log.Information(
                        "Odczyt obecności kadr (Baza: {Database}, Okres: {Period}): listy {Payroll}/{PayrollPrev}, PIT {Pit}/{PitPrev}, nowe umowy {Started}/{StartedPrev}, ZUS {Zus}/{ZusPrev}, umowy {Contracts}, ubezp. właśc. {Owner}, {ElapsedMs} ms",
                        logDatabase, period, item.PayrollCurrent, item.PayrollPrevious, item.PitCurrent, item.PitPrevious,
                        item.ContractsStartedCurrent, item.ContractsStartedPrevious, item.ZusCurrent, item.ZusPrevious,
                        item.ContractPersons, item.OwnerInsurances, watch.ElapsedMilliseconds);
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
                    Log.Warning("Odczyt obecności kadr nie powiódł się (Baza: {Database}, Okres: {Period}): {Message}", logDatabase, period, ex.Message);
                }
                catch (Exception ex)
                {
                    // Do odpowiedzi tylko stały tekst (+ numer SQL); pełny komunikat wyłącznie w logu serwera.
                    MarkFailed(item, ex.GetBaseException() is SqlException sql
                        ? $"Błąd bazy danych podczas odczytu (SQL {sql.Number})."
                        : "Nie udało się odczytać tej bazy (szczegóły w logu serwera).");
                    Log.Warning(ex, "Odczyt obecności kadr nie powiódł się (Baza: {Database}, Okres: {Period}): {Message}",
                        logDatabase, period, ex.GetBaseException().Message);
                }
            }

            return response;
        }

        private static void MarkFailed(KadryObecnoscItem item, string error)
        {
            item.Status = KadryObecnoscStatus.Failed;
            item.Error = error;
            item.ZusCurrent = item.ZusPrevious = item.PitCurrent = item.PitPrevious = item.ContractPersons = item.OwnerInsurances = null;
            item.PayrollCurrent = item.PayrollPrevious = item.ContractsStartedCurrent = item.ContractsStartedPrevious = null;
        }

        private static Exception ConfigurationError(string message) => new KzmConfigurationException(message);

        private static async Task<KadryObecnoscItem> ReadDatabaseAsync(SqlConnection connection, DateTime start, CancellationToken cancellationToken)
        {
            DateTime previous = start.AddMonths(-1);
            return new KadryObecnoscItem
            {
                ZusCurrent = await CountAsync(connection, ZusSql, start, cancellationToken),
                ZusPrevious = await CountAsync(connection, ZusSql, previous, cancellationToken),
                PitCurrent = await CountAsync(connection, PitSql, start, cancellationToken),
                PitPrevious = await CountAsync(connection, PitSql, previous, cancellationToken),
                ContractPersons = await CountAsync(connection, ContractsSql, start, cancellationToken),
                OwnerInsurances = await CountAsync(connection, OwnerInsuranceSql, start, cancellationToken),
                PayrollCurrent = await CountAsync(connection, PayrollSql, start, cancellationToken),
                PayrollPrevious = await CountAsync(connection, PayrollSql, previous, cancellationToken),
                ContractsStartedCurrent = await CountAsync(connection, ContractsStartedSql, start, cancellationToken),
                ContractsStartedPrevious = await CountAsync(connection, ContractsStartedSql, previous, cancellationToken),
            };
        }

        /// <summary>Jedno zapytanie zwracające jedną liczbę (kolumna Cnt); @m = pierwszy dzień miesiąca, @end = pierwszy dzień następnego.</summary>
        private static async Task<int> CountAsync(SqlConnection connection, string sql, DateTime month, CancellationToken cancellationToken)
        {
            string trimmed = sql.Trim();
            if (!trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) || ForbiddenSqlRegex.IsMatch(trimmed))
            {
                throw new InvalidOperationException("Odrzucono zapytanie: dozwolone są wyłącznie pojedyncze SELECT-y.");
            }

            await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
            command.Parameters.Add("@m", System.Data.SqlDbType.DateTime2).Value = month;
            command.Parameters.Add("@end", System.Data.SqlDbType.DateTime2).Value = month.AddMonths(1);
            object value = await command.ExecuteScalarAsync(cancellationToken);
            return value == null || value == DBNull.Value ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
    }
}
