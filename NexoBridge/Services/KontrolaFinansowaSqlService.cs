using Microsoft.Data.SqlClient;
using NexoBridge.Models;
using Serilog;
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace NexoBridge.Services
{
    /// <summary>Brak DB_SERVER / DB_READ_USER / DB_READ_PASS albo konto odczytu ma uprawnienia administratora - endpoint zwraca 503.</summary>
    public class KontrolaFinansowaConfigurationException : Exception
    {
        public KontrolaFinansowaConfigurationException(string message) : base(message) { }
    }

    /// <summary>Baza nie istnieje albo nazwa jest niepoprawna - wpis tej bazy dostaje status FAILED.</summary>
    public class KontrolaFinansowaNotFoundException : Exception
    {
        public KontrolaFinansowaNotFoundException(string message) : base(message) { }
    }

    /// <summary>Inne żądanie odczytu trwa dłużej niż most chce czekać - endpoint zwraca 503 (bez nagłówka aktualizacji mostu,
    /// więc klient Klasyfikatora tego nie ponawia automatycznie).</summary>
    public class KontrolaFinansowaBusyException : Exception
    {
        public KontrolaFinansowaBusyException(string message) : base(message) { }
    }

    /// <summary>
    /// "Kontrola RZiS i CIT": odczyt FAKTÓW z baz Rewizora (Nexo_*) za miesiąc - rok obrachunkowy, instancje i wyliczone RZiS, obroty kont
    /// wynikowych, podpięcia kont do RZiS i CIT, zaliczki CIT. WYŁĄCZNIE SELECT, konto DB_READ_USER / DB_READ_PASS,
    /// ApplicationIntent=ReadOnly, bez Sfery - żadnych zapisów w Nexo. Zapytania przeniesione z prototypu NexoBridgeKonsola
    /// (Program.KontrolaFinansowa.cs, --kzf), sprawdzone na bazach produkcyjnych (EMTRIBUTUM, BUDOM, WWS PARTNER, NOMEST, SmartBest).
    /// Most nie ocenia niczego - reguły liczy Klasyfikator. Do logów trafiają wyłącznie baza, okres, liczby i czasy
    /// (nigdy kwoty ani nazwy kont).
    ///
    /// Miesiąc M: rok obrachunkowy to ten, który obejmuje cały M; analysisFrom = jego początek, analysisTo = ostatni dzień M.
    /// Obroty: wszystkie statusy dokumentów (RZiS Rewizora też je liczy), bez BO (Typ 3), po DataZapisu, w walucie bazowej.
    /// </summary>
    public class KontrolaFinansowaSqlService
    {
        public const int MaxClientDatabases = KontrolaFinansowaLogic.MaxClientDatabases;

        // Naraz działa jeden odczyt (zapytania o księgi są ciężkie); drugie żądanie czeka GateWait, potem dostaje 503.
        private readonly SemaphoreSlim readGate = new(1, 1);

        /// <summary>Łączny czas pracy nad jednym żądaniem; po nim pozostałe bazy dostają FAILED. Ustawialny tylko do kontroli w Konsoli.</summary>
        public TimeSpan RequestBudget { get; internal set; } = TimeSpan.FromMinutes(KontrolaFinansowaLogic.RequestBudgetMinutes);

        /// <summary>Jak długo drugie żądanie czeka na koniec trwającego odczytu. Ustawialny tylko do kontroli w Konsoli.</summary>
        public TimeSpan GateWait { get; internal set; } = TimeSpan.FromSeconds(KontrolaFinansowaLogic.GateWaitSeconds);

        // Osobny (dłuższy niż w KZM) limit polecenia: obroty roku liczone są po całej księdze bazy.
        private const int CommandTimeoutSeconds = 90;
        private const string NexoDatabasePrefix = GratyfikantReadOnlyAccess.NexoDatabasePrefix;
        private const string ReadWhat = "kontroli RZiS i CIT";
        private const string ApplicationName = "NexoBridge-KontrolaFinansowa";
        private const string Schema = "ModelDanychContainer.";

        // ------------------------------------------------------------------------------------------------
        // Zapytania (tylko SELECT, parametry; jedyne składane liczby to id całkowite z samej bazy - patrz ValuesSql)
        // ------------------------------------------------------------------------------------------------

        /// <summary>Czy to baza z tabelami Rewizora (rok obrachunkowy, sprawozdania, księgi, deklaracje): brak którejkolwiek = NOT_APPLICABLE.</summary>
        public const string ProbeSql = $@"
            SELECT OBJECT_ID(N'{Schema}OkresyObrachunkowe') AS A,
                   OBJECT_ID(N'{Schema}SprawozdaniaFinansowe2') AS B,
                   OBJECT_ID(N'{Schema}WyliczoneSprawozdaniaFinansowe2') AS C,
                   OBJECT_ID(N'{Schema}PozycjeDokumentowKsiegowych') AS D,
                   OBJECT_ID(N'{Schema}Deklaracje') AS E";

        /// <summary>Rok obrachunkowy obejmujący cały miesiąc (@start = pierwszy dzień, @last = ostatni dzień miesiąca).</summary>
        public const string FiscalYearSql = $@"
            SELECT TOP 1 o.Id, o.Okres_DataPoczatkowa AS Od, o.Okres_DataKoncowa AS Do
            FROM {Schema}OkresyObrachunkowe o
            WHERE CAST(o.Okres_DataPoczatkowa AS date) <= @start AND CAST(o.Okres_DataKoncowa AS date) >= @last
            ORDER BY o.Okres_DataPoczatkowa DESC, o.Id DESC";

        /// <summary>Instancje RZiS (Typ 2) i CIT (Typ 3 z zaliczkami CIT; załączniki i CIT-8E nie mają podpięć kont) w roku obrachunkowym.</summary>
        public const string StatementsSql = $@"
            SELECT sf.Id AS InstanceId, sf.DefinicjaId, d.Nazwa AS DefNazwa, d.Typ
            FROM {Schema}SprawozdaniaFinansowe2 sf
            JOIN {Schema}DefinicjeSprawozdanFinansowych2 d ON d.Id = sf.DefinicjaId
            WHERE sf.OkresObrachunkowyId = @oo AND (d.Typ = 2 OR (d.Typ = 3 AND d.Nazwa LIKE N'%zaliczki%CIT%'))
            ORDER BY d.Typ, sf.Id";

        /// <summary>Wyliczone RZiS roku kończące się w @to (najnowsze pierwsze; data wyliczenia jest bez godziny, więc dalej po Id).</summary>
        public const string ComputedSql = $@"
            SELECT TOP (20) w.Id, w.DefinicjaId, d.Nazwa AS DefNazwa,
                   ISNULL(w.SprawozdanieId, (SELECT TOP 1 sf.Id FROM {Schema}SprawozdaniaFinansowe2 sf
                                             WHERE sf.DefinicjaId = w.DefinicjaId AND sf.OkresObrachunkowyId = w.OkresObrachunkowyId ORDER BY sf.Id)) AS InstanceId,
                   w.Okres_DataPoczatkowa AS Od, w.Okres_DataKoncowa AS Do, w.DataWyliczenia
            FROM {Schema}WyliczoneSprawozdaniaFinansowe2 w
            JOIN {Schema}DefinicjeSprawozdanFinansowych2 d ON d.Id = w.DefinicjaId
            WHERE d.Typ = 2 AND w.OkresObrachunkowyId = @oo AND CAST(w.Okres_DataKoncowa AS date) = @to
            ORDER BY w.DataWyliczenia DESC, w.Id DESC";

        /// <summary>Najnowszy wyliczony RZiS roku (dowolny okres) - tylko do rozpoznania używanej definicji.</summary>
        public const string LatestComputedSql = $@"
            SELECT TOP 1 w.Id, w.DefinicjaId,
                   ISNULL(w.SprawozdanieId, (SELECT TOP 1 sf.Id FROM {Schema}SprawozdaniaFinansowe2 sf
                                             WHERE sf.DefinicjaId = w.DefinicjaId AND sf.OkresObrachunkowyId = w.OkresObrachunkowyId ORDER BY sf.Id)) AS InstanceId,
                   w.Okres_DataPoczatkowa AS Od, w.Okres_DataKoncowa AS Do, w.DataWyliczenia
            FROM {Schema}WyliczoneSprawozdaniaFinansowe2 w
            JOIN {Schema}DefinicjeSprawozdanFinansowych2 d ON d.Id = w.DefinicjaId
            WHERE d.Typ = 2 AND w.OkresObrachunkowyId = @oo
            ORDER BY w.DataWyliczenia DESC, w.Id DESC";

        private const string ValuesSqlPrefix = $@"
            SELECT v.SprawozdanieId AS Wid, v.PoleId, p.Symbol, p.Nazwa, p.NazwaPolaWysylki AS Kod, SUM(v.WartoscDecimal) AS Wartosc
            FROM {Schema}WyliczoneWartosciPolSprawozdanFinansowych2 v
            JOIN {Schema}DefinicjePolSprawozdanFinansowych2 p ON p.Id = v.PoleId
            JOIN {Schema}DefinicjeKolumnSprawozdanFinansowych2 k ON k.Id = v.KolumnaId
            WHERE k.Funkcja = @kolumna AND v.SprawozdanieId IN (";

        private const string ValuesSqlSuffix = @")
            GROUP BY v.SprawozdanieId, v.PoleId, p.Symbol, p.Nazwa, p.NazwaPolaWysylki
            ORDER BY v.SprawozdanieId, v.PoleId";

        /// <summary>Wartości pozycji wyliczonych RZiS w kolumnie bieżącej. Lista id to wyłącznie liczby całkowite z bazy (nie tekst z żądania).</summary>
        public static string ValuesSql(IEnumerable<int> computedIds)
        {
            var ids = computedIds.Distinct().ToList();
            return ValuesSqlPrefix + (ids.Count == 0 ? "0" : string.Join(",", ids.Select(i => i.ToString(CultureInfo.InvariantCulture)))) + ValuesSqlSuffix;
        }

        /// <summary>Konta wynikowe (syntetyczne Typ 3, Poziom 1) z obrotami w [@from, @toExcl): narastająco i w miesiącu (od @start).</summary>
        public const string TurnoversSql = $@"
            SELECT s.Id, s.Numer, s.Nazwa,
                   SUM(ISNULL(p.KwotaWinienWWalucieBazowej, ISNULL(p.KwotaWinien, 0))) AS WnYtd,
                   SUM(ISNULL(p.KwotaMaWWalucieBazowej, ISNULL(p.KwotaMa, 0))) AS MaYtd,
                   SUM(CASE WHEN b.DataZapisu >= @start THEN ISNULL(p.KwotaWinienWWalucieBazowej, ISNULL(p.KwotaWinien, 0)) ELSE 0 END) AS WnMonth,
                   SUM(CASE WHEN b.DataZapisu >= @start THEN ISNULL(p.KwotaMaWWalucieBazowej, ISNULL(p.KwotaMa, 0)) ELSE 0 END) AS MaMonth
            FROM {Schema}PozycjeDokumentowKsiegowych p
            JOIN {Schema}GrupyPozycjiDokumentowKsiegowych g ON g.Id = p.Grupa_Id
            JOIN {Schema}BazoweDokumentyKsiegowe b ON b.Id = g.DokumentKsiegowy_Id
            JOIN {Schema}KontaKsiegowe k ON k.Id = p.Konto_Id
            JOIN {Schema}DefinicjeKontKsiegowych d ON d.Id = k.Definicja_Id
            JOIN {Schema}DefinicjeKontKsiegowych s ON s.Id = ISNULL(d.KontoSyntetyczne_Id, d.Id)
            WHERE b.OkresObrachunkowy_Id = @oo AND b.DataZapisu >= @from AND b.DataZapisu < @toExcl AND b.Typ <> 3
              AND s.Typ = 3 AND s.Poziom = 1
            GROUP BY s.Id, s.Numer, s.Nazwa
            HAVING SUM(ISNULL(p.KwotaWinienWWalucieBazowej, ISNULL(p.KwotaWinien, 0))) <> 0
                OR SUM(ISNULL(p.KwotaMaWWalucieBazowej, ISNULL(p.KwotaMa, 0))) <> 0
            ORDER BY s.Numer, s.Id";

        /// <summary>Składniki pozycji (podpięcia kont) ze WSZYSTKICH instancji RZiS i CIT roku; konto składnika może być analityką syntetyka (SynId).</summary>
        public const string ComponentsSql = $@"
            SELECT k.SprawozdanieId AS InstanceId, k.DefinicjaId AS FieldId, p.Symbol, p.Nazwa, k.Funkcja, k.Plus,
                   s.Id AS SynId, kd.Numer AS CompNumber
            FROM {Schema}SkladnikiPolSprawozdanFinansowych2 k
            JOIN {Schema}SprawozdaniaFinansowe2 sf ON sf.Id = k.SprawozdanieId
            JOIN {Schema}DefinicjeSprawozdanFinansowych2 dd ON dd.Id = sf.DefinicjaId
            JOIN {Schema}DefinicjePolSprawozdanFinansowych2 p ON p.Id = k.DefinicjaId
            JOIN {Schema}DefinicjeKontKsiegowych kd ON kd.Id = k.DefinicjaKontaKsiegowegoId
            JOIN {Schema}DefinicjeKontKsiegowych s ON s.Id = ISNULL(kd.KontoSyntetyczne_Id, kd.Id)
            WHERE sf.OkresObrachunkowyId = @oo AND (dd.Typ = 2 OR (dd.Typ = 3 AND dd.Nazwa LIKE N'%zaliczki%CIT%'))
            ORDER BY k.SprawozdanieId, k.DefinicjaId, kd.Numer, k.Id";

        /// <summary>Zaliczki CIT i CIT-8E z okresem w roku obrachunkowym do końca miesiąca (także robocze i korekty - flagi dla Klasyfikatora).</summary>
        public const string DeclarationsSql = $@"
            SELECT d.Id, d.Nazwa, d.Okres_DataPoczatkowa AS Od, d.Okres_DataKoncowa AS Do, d.WersjaRobocza, d.Korekta, d.KwotaZobowiazania
            FROM {Schema}Deklaracje d
            WHERE (d.Nazwa LIKE N'Zaliczka%CIT%' OR d.Nazwa LIKE N'%CIT-8E%')
              AND CAST(d.Okres_DataPoczatkowa AS date) >= @from AND CAST(d.Okres_DataKoncowa AS date) <= @to
            ORDER BY d.Okres_DataPoczatkowa, d.Okres_DataKoncowa, d.Id";

        /// <summary>Wszystkie zapytania (do testu strażnika "tylko SELECT").</summary>
        public static IReadOnlyList<string> AllQueries { get; } = new[]
        {
            ProbeSql, FiscalYearSql, StatementsSql, ComputedSql, LatestComputedSql, ValuesSql(new[] { 1, 2 }), TurnoversSql, ComponentsSql, DeclarationsSql,
        };

        public static bool IsValidDatabaseName(string databaseName) => GratyfikantReadOnlyAccess.IsValidDatabaseName(databaseName);

        // ------------------------------------------------------------------------------------------------
        // Odczyt
        // ------------------------------------------------------------------------------------------------

        /// <summary>
        /// Fakty dla każdej pozycji żądania za miesiąc (kolejność i liczba wpisów jak w żądaniu, z pominięciem powtórzonej pary NIP + baza);
        /// bazę wspólną dla kilku NIP-ów czytamy raz. Naraz działa jeden odczyt (drugi czeka GateWait, potem
        /// KontrolaFinansowaBusyException). Błąd jednej bazy daje FAILED dla niej i nie przerywa pozostałych. Po RequestBudget albo po
        /// kilku kolejnych bazach z przekroczeniem czasu pozostałe bazy dostają FAILED z powodem. Błąd konfiguracji konta odczytu
        /// przerywa całość (KontrolaFinansowaConfigurationException).
        /// </summary>
        public async Task<KzfReadResponse> ReadAsync(
            int year, int month, IReadOnlyList<KadryClientDatabase> databases, CancellationToken cancellationToken)
        {
            var response = new KzfReadResponse { PeriodYear = year, PeriodMonth = month };
            var entries = KontrolaFinansowaLogic.PlanEntries(databases);

            if (!await readGate.WaitAsync(GateWait, cancellationToken))
            {
                throw new KontrolaFinansowaBusyException(KontrolaFinansowaLogic.BusyText);
            }

            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                budget.CancelAfter(RequestBudget);
                await ReadEntriesAsync(year, month, entries, response, budget, cancellationToken);
            }
            finally
            {
                readGate.Release();
            }

            return response;
        }

        private static async Task ReadEntriesAsync(
            int year, int month, IReadOnlyList<KontrolaFinansowaLogic.PlannedEntry> entries, KzfReadResponse response,
            CancellationTokenSource budget, CancellationToken cancellationToken)
        {
            GratyfikantReadOnlyAccess.GetCredentials(ConfigurationError, out string server, out string user, out string password);

            await using var master = new SqlConnection(BuildConnectionString(server, user, password, "master"));
            await master.OpenAsync(cancellationToken);
            await GratyfikantReadOnlyAccess.EnsureReadOnlyLoginAsync(master, user, ReadWhat, ConfigurationError, cancellationToken);

            string period = $"{year}-{month:00}";
            var guard = new KontrolaFinansowaLogic.ReadGuard();
            var read = new Dictionary<string, KzfClientResult>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var client = entry.Client;
                var item = KontrolaFinansowaLogic.NewResult(client);
                // Nazwa z żądania trafia do logu dopiero po walidacji.
                string logDatabase = entry.ReadKey != null ? client.DatabaseName.Trim() : "(niepoprawna nazwa)";
                response.Items.Add(item);
                var watch = Stopwatch.StartNew();
                try
                {
                    if (entry.ReadKey == null)
                    {
                        throw new KontrolaFinansowaNotFoundException(KontrolaFinansowaLogic.InvalidDatabaseNameText);
                    }

                    if (read.TryGetValue(entry.ReadKey, out var already))
                    {
                        KontrolaFinansowaLogic.CopyOutcome(already, item);
                        continue;
                    }

                    if (guard.Aborted)
                    {
                        KontrolaFinansowaLogic.MarkEmpty(item, KzfStatus.Failed, guard.AbortReason);
                        continue;
                    }

                    string canonical = await GratyfikantReadOnlyAccess.ResolveDatabaseAsync(master, client.DatabaseName.Trim(), budget.Token);
                    if (canonical == null)
                    {
                        throw new KontrolaFinansowaNotFoundException("Baza nie istnieje na serwerze albo nie jest dostępna.");
                    }

                    await using var connection = new SqlConnection(BuildConnectionString(server, user, password, canonical));
                    await connection.OpenAsync(budget.Token);
                    await FillAsync(connection, year, month, item, budget.Token);
                    guard.RecordSuccess();
                    Log.Information(
                        "Odczyt KZF (Baza: {Database}, Okres: {Period}): {Status}, RZiS {Computed}, kont {Accounts}, deklaracji {Declarations}, {ElapsedMs} ms",
                        canonical, period, item.Status, item.ComputedRzis.Count, item.Accounts.Count, item.TaxDeclarations.Count, watch.ElapsedMilliseconds);
                }
                catch (KontrolaFinansowaConfigurationException)
                {
                    throw;
                }
                catch (Exception) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    // Łączny czas żądania minął w trakcie tej bazy (przerwany odczyt) - ta i kolejne bazy dostają FAILED.
                    guard.AbortBudgetExceeded();
                    KontrolaFinansowaLogic.MarkEmpty(item, KzfStatus.Failed, guard.AbortReason);
                    Log.Warning("Odczyt KZF przerwany po przekroczeniu łącznego czasu (Baza: {Database}, Okres: {Period})", logDatabase, period);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (KontrolaFinansowaNotFoundException ex)
                {
                    guard.RecordFailure(timedOut: false);
                    KontrolaFinansowaLogic.MarkEmpty(item, KzfStatus.Failed, ex.Message);
                    Log.Warning("Odczyt KZF nie powiódł się (Baza: {Database}, Okres: {Period}): {Message}", logDatabase, period, ex.Message);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    bool timedOut = KontrolaFinansowaLogic.IsTimeout(ex);
                    guard.RecordFailure(timedOut);
                    // Do odpowiedzi tylko stały tekst (+ numer SQL); pełny komunikat wyłącznie w logu serwera.
                    KontrolaFinansowaLogic.MarkEmpty(item, KzfStatus.Failed, ex.GetBaseException() is SqlException sql
                        ? $"Błąd bazy danych podczas odczytu kontroli RZiS i CIT (SQL {sql.Number})."
                        : "Nie udało się odczytać danych kontroli RZiS i CIT z tej bazy (szczegóły w logu serwera).");
                    Log.Warning(ex, "Odczyt KZF nie powiódł się (Baza: {Database}, Okres: {Period}, przekroczenie czasu: {Timeout}): {Message}",
                        logDatabase, period, timedOut, ex.GetBaseException().Message);
                }
                finally
                {
                    // Pozycja skopiowana z już odczytanej bazy zachowuje jej czas odczytu.
                    item.ReadAt ??= KontrolaFinansowaLogic.UtcText(DateTime.UtcNow);
                    if (entry.ReadKey != null && !read.ContainsKey(entry.ReadKey) && item.Status != null) read[entry.ReadKey] = item;
                }
            }
        }

        private static async Task FillAsync(SqlConnection connection, int year, int month, KzfClientResult item, CancellationToken ct)
        {
            DateTime start = new(year, month, 1);
            DateTime last = KontrolaFinansowaLogic.LastDayOfMonth(year, month);

            var probe = await QueryAsync(connection, ProbeSql, null, ct);
            if (probe.Count == 0 || probe[0].Values.Any(v => v == null))
            {
                KontrolaFinansowaLogic.MarkEmpty(item, KzfStatus.NotApplicable, KontrolaFinansowaLogic.NotApplicableNoTables);
                return;
            }

            var fiscalYears = await QueryAsync(connection, FiscalYearSql, p =>
            {
                p.Add("@start", SqlDbType.Date).Value = start;
                p.Add("@last", SqlDbType.Date).Value = last;
            }, ct);
            if (fiscalYears.Count == 0)
            {
                KontrolaFinansowaLogic.MarkEmpty(item, KzfStatus.NotApplicable, KontrolaFinansowaLogic.NotApplicableNoFiscalYear);
                return;
            }

            int oo = Int(fiscalYears[0]["Id"]).Value;
            DateTime from = Date(fiscalYears[0]["Od"]).Value.Date;
            DateTime toExcl = start.AddMonths(1);
            Action<SqlParameterCollection> ooParam = p => p.Add("@oo", SqlDbType.Int).Value = oo;
            Action<SqlParameterCollection> periodParams = p =>
            {
                p.Add("@oo", SqlDbType.Int).Value = oo;
                p.Add("@from", SqlDbType.DateTime2).Value = from;
                p.Add("@to", SqlDbType.Date).Value = last;
                p.Add("@toExcl", SqlDbType.DateTime2).Value = toExcl;
                p.Add("@start", SqlDbType.DateTime2).Value = start;
            };

            item.Status = KzfStatus.Ok;
            item.Error = null;
            item.FiscalYear = new KzfFiscalYear { Id = oo, From = KontrolaFinansowaLogic.DateText(Date(fiscalYears[0]["Od"])), To = KontrolaFinansowaLogic.DateText(Date(fiscalYears[0]["Do"])) };
            item.AnalysisFrom = KontrolaFinansowaLogic.DateText(from);
            item.AnalysisTo = KontrolaFinansowaLogic.DateText(last);

            item.Statements = (await QueryAsync(connection, StatementsSql, ooParam, ct)).Select(r => new KzfStatement
            {
                InstanceId = Int(r["InstanceId"]) ?? 0,
                DefinitionId = Int(r["DefinicjaId"]) ?? 0,
                Name = Str(r["DefNazwa"]),
                Kind = KontrolaFinansowaLogic.StatementKind(Int(r["Typ"]) ?? 0),
            }).ToList();

            // Podpięcia kont - potrzebne też do wyboru pozycji w wyliczonych RZiS.
            var components = (await QueryAsync(connection, ComponentsSql, ooParam, ct)).Select(r => new KontrolaFinansowaLogic.ComponentRow
            {
                InstanceId = Int(r["InstanceId"]) ?? 0,
                FieldId = Int(r["FieldId"]) ?? 0,
                FieldSymbol = Str(r["Symbol"]),
                FieldName = Str(r["Nazwa"]),
                Function = KontrolaFinansowaLogic.ToGuidOrEmpty(r["Funkcja"]),
                Plus = Bool(r["Plus"]),
                AccountId = Int(r["SynId"]) ?? 0,
                AccountNumber = Str(r["CompNumber"]),
            }).ToList();

            var computed = (await QueryAsync(connection, ComputedSql, periodParams, ct)).Select(ToComputedRow).ToList();
            var values = new List<KontrolaFinansowaLogic.ValueRow>();
            if (computed.Count > 0)
            {
                var valueRows = await QueryAsync(connection, ValuesSql(computed.Select(c => c.Id)),
                    p => p.Add("@kolumna", SqlDbType.UniqueIdentifier).Value = KontrolaFinansowaLogic.ColumnCurrent, ct);
                values = valueRows.Select(r => new KontrolaFinansowaLogic.ValueRow
                {
                    ReportId = Int(r["Wid"]) ?? 0,
                    FieldId = Int(r["PoleId"]) ?? 0,
                    Symbol = Str(r["Symbol"]),
                    Name = Str(r["Nazwa"]),
                    Code = Str(r["Kod"]),
                    Value = Dec(r["Wartosc"]),
                }).ToList();
            }
            item.ComputedRzis = KontrolaFinansowaLogic.BuildComputedRzis(computed, values, components);

            var latest = await QueryAsync(connection, LatestComputedSql, ooParam, ct);
            item.LatestComputedRzis = KontrolaFinansowaLogic.BuildLatestRzis(latest.Count > 0 ? ToComputedRow(latest[0]) : null);

            var turnovers = (await QueryAsync(connection, TurnoversSql, periodParams, ct)).Select(r => new KontrolaFinansowaLogic.TurnoverRow
            {
                Id = Int(r["Id"]) ?? 0,
                Number = Str(r["Numer"]),
                Name = Str(r["Nazwa"]),
                DebitYtd = Dec(r["WnYtd"]) ?? 0m,
                CreditYtd = Dec(r["MaYtd"]) ?? 0m,
                DebitMonth = Dec(r["WnMonth"]) ?? 0m,
                CreditMonth = Dec(r["MaMonth"]) ?? 0m,
            }).ToList();
            item.Accounts = KontrolaFinansowaLogic.BuildAccounts(turnovers, components);

            item.TaxDeclarations = (await QueryAsync(connection, DeclarationsSql, periodParams, ct)).Select(r => new KzfTaxDeclaration
            {
                Id = Int(r["Id"]) ?? 0,
                Name = Str(r["Nazwa"]),
                PeriodFrom = KontrolaFinansowaLogic.DateText(Date(r["Od"])),
                PeriodTo = KontrolaFinansowaLogic.DateText(Date(r["Do"])),
                IsDraft = Bool(r["WersjaRobocza"]),
                IsCorrection = Bool(r["Korekta"]),
                Amount = Dec(r["KwotaZobowiazania"]),
            }).ToList();
        }

        private static KontrolaFinansowaLogic.ComputedRow ToComputedRow(Dictionary<string, object> r) => new()
        {
            Id = Int(r["Id"]) ?? 0,
            DefinitionId = Int(r["DefinicjaId"]) ?? 0,
            DefinitionName = r.TryGetValue("DefNazwa", out object name) ? Str(name) : null,
            InstanceId = Int(r["InstanceId"]),
            From = Date(r["Od"]),
            To = Date(r["Do"]),
            ComputedOn = Date(r["DataWyliczenia"]),
        };

        // ------------------------------------------------------------------------------------------------
        // Połączenie i zapytania (tylko SELECT)
        // ------------------------------------------------------------------------------------------------

        private static Exception ConfigurationError(string message) => new KontrolaFinansowaConfigurationException(message);

        /// <summary>Połączenia bez puli: po odczycie bazy nie zostaje bezczynna sesja (przy 400 bazach byłoby ich do 400).</summary>
        public static string BuildConnectionString(string server, string user, string password, string database) =>
            new SqlConnectionStringBuilder(GratyfikantReadOnlyAccess.BuildConnectionString(server, user, password, database, ApplicationName))
            {
                Pooling = false,
            }.ConnectionString;

        private static async Task<List<Dictionary<string, object>>> QueryAsync(
            SqlConnection connection, string sql, Action<SqlParameterCollection> parameters, CancellationToken cancellationToken)
        {
            if (!KontrolaFinansowaLogic.IsReadOnlySelect(sql))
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
    }
}
