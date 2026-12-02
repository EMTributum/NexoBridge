using Microsoft.Data.SqlClient;
using NexoBridge.Models;
using Serilog;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace NexoBridge.Services
{
    /// <summary>Brak DB_SERVER / DB_READ_USER / DB_READ_PASS albo konto odczytu ma uprawnienia administratora -
    /// endpoint zwraca 503. Nie ma cofania do DB_USER.</summary>
    public class KadryFirmaSzczegolyConfigurationException : Exception
    {
        public KadryFirmaSzczegolyConfigurationException(string message) : base(message) { }
    }

    /// <summary>Baza nie istnieje albo jest niedostępna - endpoint zwraca 404.</summary>
    public class KadryFirmaSzczegolyNotFoundException : Exception
    {
        public KadryFirmaSzczegolyNotFoundException(string message) : base(message) { }
    }

    /// <summary>
    /// Szczegóły kadrowe jednej firmy (bazy Gratyfikanta) za miesiąc: listy płac i rachunków, osoby wg rodzaju umowy,
    /// umowy kończące się w oknie dat oraz deklaracje (DRA i zaliczka miesięczna od wypłat, dawny PIT-4).
    /// WYŁĄCZNIE SELECT, konto DB_READ_USER / DB_READ_PASS, ApplicationIntent=ReadOnly, bez Sfery. Bez PESEL i adresów.
    /// Zapytania sprawdzone w NexoBridgeKonsola (--kd-listy, --kd-umowy, --kd-konczace, --kd-deklaracje).
    /// Każda sekcja liczona niezależnie: błąd sekcji = null + krótki komunikat w SectionErrors, szczegóły tylko w logu
    /// (bez danych osobowych).
    ///
    /// Pułapki (z prototypu):
    ///  - rodzaj umowy: UmowyPracownicze_UmowaPracowniczaGr.TypUmowyPracowniczej_Id -> TypyUmowPracowniczychGrHistoria.Id
    ///    -> TypUmowyPracowniczejDlaKtoregoHistoria_Id -> TypyUmowPracowniczychGr.Id (stałe Id, patrz KadryFirmaSzczegolyLogic);
    ///  - ciąg umowy = wiersz główny + aneksy (UmowaGlowna_Id); liczy się najnowszy wiersz, umowa główna kończy się dzień
    ///    przed aneksem; OkresObowiazywania_DataKoncowa NIE jest używana (to nie jest data końca obowiązywania);
    ///  - rozwiązanie: JestRozwiazana = 1 i OstatniDzien = DataRozwiazania;
    ///  - DRA: kolumn Platnik_Id / StatusWysylki nie czytamy (brak w starszych bazach).
    /// </summary>
    public class KadryFirmaSzczegolySqlService
    {
        private const int CommandTimeoutSeconds = 60;
        public const int DefaultEndingDays = 30;
        public const int MaxEndingDays = 365;
        public const string PitName = "Zaliczka miesięczna od wypłat";

        // ---- 1) listy płac i rachunków za miesiąc (ListyWynagrodzen.Miesiac), także zrobione ręcznie ----------
        private const string ListsSql = @"
            SELECT l.Id, l.Numer_PelnaSygnatura AS Number, l.Tytul AS Title, l.Zatwierdzona AS Approved,
                   CASE WHEN lr.Id IS NOT NULL THEN 1 ELSE 0 END AS IsBills,
                   SUM(CASE WHEN wy.Id IS NOT NULL THEN 1 ELSE 0 END) AS PayoutCount,
                   SUM(CASE WHEN ra.Id IS NOT NULL THEN 1 ELSE 0 END) AS BillCount,
                   ISNULL(SUM(w.Brutto), 0) AS Gross,
                   ISNULL(SUM(w.Netto), 0) AS Net,
                   ISNULL(SUM(w.DoWyplaty), 0) AS ToPay,
                   ISNULL(SUM(w.ZaliczkaNaPodatek), 0) AS Pit,
                   ISNULL(SUM(w.WplataPodstawowaPracodawcyNaPPK + w.WplataDodatkowaPracodawcyNaPPK), 0) AS PpkEmployer,
                   ISNULL(SUM(w.WplataPodstawowaPracownikaNaPPK + w.WplataDodatkowaPracownikaNaPPK), 0) AS PpkEmployee,
                   ISNULL(SUM(w.SkladkaEmerytalnaPracownika + w.SkladkaRentowaPracownika + w.SkladkaChorobowa + w.SkladkaWypadkowaPracownika), 0) AS ZusEmployee,
                   ISNULL(SUM(w.SkladkaEmerytalnaPracodawcy + w.SkladkaRentowaPracodawcy + w.SkladkaWypadkowa + w.SkladkaChorobowaPracodawcy), 0) AS ZusEmployer,
                   ISNULL(SUM(w.FP + w.FGSP + w.FEP), 0) AS Funds,
                   ISNULL(SUM(w.SkladkaZdrowotna), 0) AS Health,
                   ISNULL(SUM(w.ObciazeniePracodawcy), 0) AS EmployerCost
            FROM ModelDanychContainer.ListyWynagrodzen l
            LEFT JOIN ModelDanychContainer.ListyWynagrodzen_ListaRachunkow lr ON lr.Id = l.Id
            LEFT JOIN ModelDanychContainer.Wynagrodzenia w ON w.ListaWynagrodzen_Id = l.Id
            LEFT JOIN ModelDanychContainer.Wynagrodzenia_Wyplata wy ON wy.Id = w.Id
            LEFT JOIN ModelDanychContainer.Wynagrodzenia_RachunekDoUmowyPracowniczej ra ON ra.Id = w.Id
            WHERE l.Miesiac >= @start AND l.Miesiac < @end
            GROUP BY l.Id, l.Numer_PelnaSygnatura, l.Tytul, l.Zatwierdzona, lr.Id
            ORDER BY l.Id";

        // ---- 2) osoby z umową aktywną w miesiącu (wiersz umowy/aneksu nachodzi na miesiąc) ------------------
        private const string ContractsJoin = @"
            FROM ModelDanychContainer.UmowyPracownicze u
            JOIN ModelDanychContainer.UmowyPracownicze_UmowaPracowniczaGr g ON g.Id = u.Id
            LEFT JOIN ModelDanychContainer.TypyUmowPracowniczychGrHistoria th ON th.Id = g.TypUmowyPracowniczej_Id
            LEFT JOIN ModelDanychContainer.TypyUmowPracowniczychGr tg ON tg.Id = th.TypUmowyPracowniczejDlaKtoregoHistoria_Id
            LEFT JOIN ModelDanychContainer.RodzajeUmowPracowniczychGr r ON r.Id = g.RodzajUmowyPracowniczej_Id";

        private const string ContractsSql = @"
            SELECT DISTINCT u.Pracownik_Id AS PersonId, u.Typ AS ContractType, tg.Id AS TypeGroupId, tg.RodzajPrzychodu AS IncomeKind
            " + ContractsJoin + @"
            WHERE u.PierwszyDzienObowiazywania < @end
              AND (u.OstatniDzienObowiazywania IS NULL OR u.OstatniDzienObowiazywania >= @start)";

        private const string ContractsTotalSql = @"
            SELECT COUNT(DISTINCT u.Pracownik_Id) AS Persons
            FROM ModelDanychContainer.UmowyPracownicze u
            WHERE u.PierwszyDzienObowiazywania < @end
              AND (u.OstatniDzienObowiazywania IS NULL OR u.OstatniDzienObowiazywania >= @start)";

        // ---- 3) umowy kończące się: ostatni wiersz ciągu umowa+aneksy, bez rozwiązanych i bezterminowych ------
        private const string EndingSql = @"
            SELECT x.Id, x.ContractType, x.TypeGroupId, x.IncomeKind, x.TypeName, x.KindName, x.LastDay, x.FirstName, x.LastName,
                   CASE WHEN EXISTS (SELECT 1 FROM ModelDanychContainer.UmowyPracownicze n
                                     WHERE n.Pracownik_Id = x.PersonId AND n.PierwszyDzienObowiazywania > x.LastDay)
                        THEN 1 ELSE 0 END AS HasNextContract
            FROM (SELECT u.Id, u.Pracownik_Id AS PersonId, u.JestRozwiazana, u.Typ AS ContractType,
                         tg.Id AS TypeGroupId, tg.RodzajPrzychodu AS IncomeKind, tg.Nazwa AS TypeName, r.Nazwa AS KindName,
                         u.OstatniDzienObowiazywania AS LastDay, o.Imie AS FirstName, o.Nazwisko AS LastName,
                         ROW_NUMBER() OVER (PARTITION BY ISNULL(g.UmowaGlowna_Id, u.Id)
                                            ORDER BY u.PierwszyDzienObowiazywania DESC, u.Id DESC) AS Nr
                  " + ContractsJoin + @"
                  JOIN ModelDanychContainer.PracownicyGr pg ON pg.Id = u.Pracownik_Id
                  JOIN ModelDanychContainer.Pracownicy pr ON pr.Id = pg.Pracownik_Id
                  JOIN ModelDanychContainer.Osoby o ON o.Id = pr.Osoba_Id) x
            WHERE x.Nr = 1 AND x.JestRozwiazana = 0 AND x.LastDay IS NOT NULL
              AND x.LastDay >= @from AND x.LastDay <= @to
            ORDER BY x.LastDay, x.LastName, x.FirstName";

        // ---- 4) deklaracje: DRA (DeklaracjeZUS + DeklaracjeDRA) i zaliczka miesięczna od wypłat ---------------
        private const string ZusSql = @"
            SELECT z.Id, z.DataNaliczenia AS CalculatedAt, z.WyslanyDoPlatnika AS SentToPlatnik,
                   d.Id AS DraId, d.Numer AS Number, d.DlaPracownikow AS ForEmployees,
                   d.KwotaSpoleczne AS Social, d.KwotaZdrowotne AS Health, d.KwotaFPiFGSP AS FpFgsp, d.KwotaFEP AS Fep,
                   (SELECT COUNT(*) FROM ModelDanychContainer.DeklaracjeRCAiRZA x WHERE x.DeklaracjaZUS_Id = z.Id) AS RcaCount,
                   (SELECT COUNT(*) FROM ModelDanychContainer.DeklaracjeRSA x WHERE x.DeklaracjaZUS_Id = z.Id) AS RsaCount
            FROM ModelDanychContainer.DeklaracjeZUS z
            LEFT JOIN ModelDanychContainer.DeklaracjeDRA d ON d.DeklaracjaZUS_Id = z.Id
            WHERE z.Miesiac >= @start AND z.Miesiac < @end
            ORDER BY z.Id, d.Id";

        private const string PitSql = @"
            SELECT d.Id, d.KwotaZobowiazania AS Amount, d.WersjaRobocza AS Draft, d.Korekta AS Correction
            FROM ModelDanychContainer.Deklaracje d
            WHERE d.Nazwa LIKE @name AND d.Okres_DataPoczatkowa >= @start AND d.Okres_DataPoczatkowa < @end
            ORDER BY d.Id";

        public async Task<KadryFirmaSzczegolyResponse> ReadAsync(
            string databaseName, int year, int month, DateTime endingFrom, int endingDays, CancellationToken cancellationToken)
        {
            GetCredentials(out string server, out string user, out string password);
            string canonical;
            await using (var master = new SqlConnection(BuildConnectionString(server, user, password, "master")))
            {
                await master.OpenAsync(cancellationToken);
                await EnsureReadOnlyLoginAsync(master, user, cancellationToken);
                canonical = await ResolveDatabaseAsync(master, databaseName.Trim(), cancellationToken);
            }

            if (canonical == null)
            {
                throw new KadryFirmaSzczegolyNotFoundException("Baza nie istnieje na serwerze albo nie jest dostępna.");
            }

            var start = new DateTime(year, month, 1);
            var response = new KadryFirmaSzczegolyResponse { Status = "OK" };

            await using var connection = new SqlConnection(BuildConnectionString(server, user, password, canonical));
            await connection.OpenAsync(cancellationToken);

            response.Lists = await RunSectionAsync(response, "lists", "Nie udało się odczytać list płac i rachunków.", canonical,
                () => ReadListsAsync(connection, start, cancellationToken), cancellationToken);
            response.Contracts = await RunSectionAsync(response, "contracts", "Nie udało się odczytać umów.", canonical,
                () => ReadContractsAsync(connection, start, cancellationToken), cancellationToken);
            response.Ending = await RunSectionAsync(response, "ending", "Nie udało się odczytać kończących się umów.", canonical,
                () => ReadEndingAsync(connection, endingFrom, endingDays, cancellationToken), cancellationToken);
            response.Declarations = await RunSectionAsync(response, "declarations", "Nie udało się odczytać deklaracji.", canonical,
                () => ReadDeclarationsAsync(connection, start, cancellationToken), cancellationToken);

            return response;
        }

        public static bool IsValidDatabaseName(string databaseName) => GratyfikantReadOnlyAccess.IsValidDatabaseName(databaseName);

        /// <summary>Błąd sekcji (poza anulowaniem) zamienia się w null + krótki komunikat; szczegóły tylko w logu.</summary>
        private static async Task<T> RunSectionAsync<T>(
            KadryFirmaSzczegolyResponse response, string key, string userMessage, string database, Func<Task<T>> read, CancellationToken cancellationToken)
            where T : class
        {
            try
            {
                return await read();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error(ex, "Szczegóły firmy: błąd sekcji {Section} (baza: {Database}).", key, database);
                response.SectionErrors[key] = userMessage;
                return null;
            }
        }

        private static async Task<KadryFirmaListsSection> ReadListsAsync(SqlConnection connection, DateTime start, CancellationToken cancellationToken)
        {
            var rows = new List<KadryFirmaListRow>();
            await QueryAsync(connection, ListsSql, PeriodParameters(start), reader =>
            {
                rows.Add(new KadryFirmaListRow
                {
                    Number = Str(reader["Number"]),
                    Title = Str(reader["Title"]),
                    IsBills = Convert.ToInt32(reader["IsBills"], CultureInfo.InvariantCulture) == 1,
                    Approved = Convert.ToBoolean(reader["Approved"], CultureInfo.InvariantCulture),
                    PayoutCount = Int(reader["PayoutCount"]),
                    BillCount = Int(reader["BillCount"]),
                    Gross = Dec(reader["Gross"]),
                    Net = Dec(reader["Net"]),
                    ToPay = Dec(reader["ToPay"]),
                    Pit = Dec(reader["Pit"]),
                    PpkEmployer = Dec(reader["PpkEmployer"]),
                    PpkEmployee = Dec(reader["PpkEmployee"]),
                    ZusEmployee = Dec(reader["ZusEmployee"]),
                    ZusEmployer = Dec(reader["ZusEmployer"]),
                    Funds = Dec(reader["Funds"]),
                    Health = Dec(reader["Health"]),
                    EmployerCost = Dec(reader["EmployerCost"]),
                });
            }, cancellationToken);
            return KadryFirmaSzczegolyLogic.BuildLists(rows);
        }

        private static async Task<KadryFirmaContractsSection> ReadContractsAsync(SqlConnection connection, DateTime start, CancellationToken cancellationToken)
        {
            var rows = new List<(int PersonId, string Category)>();
            await QueryAsync(connection, ContractsSql, PeriodParameters(start), reader =>
            {
                rows.Add((Int(reader["PersonId"]),
                    KadryFirmaSzczegolyLogic.MapContractCategory(Int(reader["ContractType"]), NullableInt(reader["TypeGroupId"]), NullableInt(reader["IncomeKind"]))));
            }, cancellationToken);

            int total = 0;
            await QueryAsync(connection, ContractsTotalSql, PeriodParameters(start), reader => total = Int(reader["Persons"]), cancellationToken);
            return KadryFirmaSzczegolyLogic.BuildContracts(rows, total);
        }

        private static async Task<KadryFirmaEndingSection> ReadEndingAsync(SqlConnection connection, DateTime from, int days, CancellationToken cancellationToken)
        {
            var section = new KadryFirmaEndingSection { From = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Days = days };
            await QueryAsync(connection, EndingSql, command =>
            {
                command.Parameters.Add("@from", System.Data.SqlDbType.DateTime2).Value = from;
                command.Parameters.Add("@to", System.Data.SqlDbType.DateTime2).Value = from.AddDays(days);
            }, reader =>
            {
                string first = Str(reader["FirstName"]);
                string last = Str(reader["LastName"]);
                section.Items.Add(new KadryFirmaEndingItem
                {
                    Name = $"{first} {last}".Trim(),
                    Category = KadryFirmaSzczegolyLogic.MapContractCategory(Int(reader["ContractType"]), NullableInt(reader["TypeGroupId"]), NullableInt(reader["IncomeKind"])),
                    TypeName = Str(reader["TypeName"]),
                    KindName = Str(reader["KindName"]),
                    EndDate = DateStr(reader["LastDay"]),
                    HasNextContract = Convert.ToInt32(reader["HasNextContract"], CultureInfo.InvariantCulture) == 1,
                });
            }, cancellationToken);
            return section;
        }

        private static async Task<KadryFirmaDeclarationsSection> ReadDeclarationsAsync(SqlConnection connection, DateTime start, CancellationToken cancellationToken)
        {
            var section = new KadryFirmaDeclarationsSection();
            await QueryAsync(connection, ZusSql, PeriodParameters(start), reader =>
            {
                bool hasDra = !Convert.IsDBNull(reader["DraId"]);
                section.Zus.Add(new KadryFirmaZusDeclaration
                {
                    Number = hasDra ? Str(reader["Number"]) : null,
                    ForEmployees = hasDra ? Convert.ToBoolean(reader["ForEmployees"], CultureInfo.InvariantCulture) : null,
                    CalculatedAt = DateStr(reader["CalculatedAt"]),
                    SentToPlatnik = Convert.ToBoolean(reader["SentToPlatnik"], CultureInfo.InvariantCulture),
                    Social = hasDra ? NullableDec(reader["Social"]) : null,
                    Health = hasDra ? NullableDec(reader["Health"]) : null,
                    FpFgsp = hasDra ? NullableDec(reader["FpFgsp"]) : null,
                    Fep = hasDra ? NullableDec(reader["Fep"]) : null,
                    RcaCount = Int(reader["RcaCount"]),
                    RsaCount = Int(reader["RsaCount"]),
                });
            }, cancellationToken);

            var pitRows = new List<KadryFirmaPit4Row>();
            await QueryAsync(connection, PitSql, command =>
            {
                AddPeriod(command, start);
                command.Parameters.Add("@name", System.Data.SqlDbType.NVarChar, 200).Value = PitName + "%";
            }, reader =>
            {
                pitRows.Add(new KadryFirmaPit4Row
                {
                    Id = Int(reader["Id"]),
                    Amount = NullableDec(reader["Amount"]),
                    Draft = Convert.ToBoolean(reader["Draft"], CultureInfo.InvariantCulture),
                    Correction = Convert.ToBoolean(reader["Correction"], CultureInfo.InvariantCulture),
                });
            }, cancellationToken);
            section.Pit4 = KadryFirmaSzczegolyLogic.ChoosePit4(pitRows);
            return section;
        }

        // ---- pomocnicze ---------------------------------------------------------------------------------------
        private static Action<SqlCommand> PeriodParameters(DateTime start) => command => AddPeriod(command, start);

        private static void AddPeriod(SqlCommand command, DateTime start)
        {
            command.Parameters.Add("@start", System.Data.SqlDbType.DateTime2).Value = start;
            command.Parameters.Add("@end", System.Data.SqlDbType.DateTime2).Value = start.AddMonths(1);
        }

        private static async Task QueryAsync(SqlConnection connection, string sql, Action<SqlCommand> addParameters, Action<SqlDataReader> onRow, CancellationToken cancellationToken)
        {
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
            addParameters(command);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                onRow(reader);
            }
        }

        private static string Str(object value) => Convert.IsDBNull(value) ? null : Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
        private static int Int(object value) => Convert.IsDBNull(value) ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        private static int? NullableInt(object value) => Convert.IsDBNull(value) ? null : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        private static decimal Dec(object value) => Convert.IsDBNull(value) ? 0m : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        private static decimal? NullableDec(object value) => Convert.IsDBNull(value) ? null : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        private static string DateStr(object value) => Convert.IsDBNull(value) ? null : Convert.ToDateTime(value, CultureInfo.InvariantCulture).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        private static Exception ConfigurationError(string message) => new KadryFirmaSzczegolyConfigurationException(message);

        private static void GetCredentials(out string server, out string user, out string password) =>
            GratyfikantReadOnlyAccess.GetCredentials(ConfigurationError, out server, out user, out password);

        private static string BuildConnectionString(string server, string user, string password, string database) =>
            GratyfikantReadOnlyAccess.BuildConnectionString(server, user, password, database, "NexoBridge-KadryFirmaSzczegoly");

        private static Task EnsureReadOnlyLoginAsync(SqlConnection connection, string expectedUser, CancellationToken cancellationToken) =>
            GratyfikantReadOnlyAccess.EnsureReadOnlyLoginAsync(connection, expectedUser, "szczegółów firmy", ConfigurationError, cancellationToken);

        private static Task<string> ResolveDatabaseAsync(SqlConnection master, string databaseName, CancellationToken cancellationToken) =>
            GratyfikantReadOnlyAccess.ResolveDatabaseAsync(master, databaseName, cancellationToken);
    }
}
