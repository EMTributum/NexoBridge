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
    /// <summary>Brak DB_SERVER / DB_READ_USER / DB_READ_PASS albo konto odczytu ma uprawnienia administratora - endpoint zwraca 503.</summary>
    public class SprawozdaniaConfigurationException : Exception
    {
        public SprawozdaniaConfigurationException(string message) : base(message) { }
    }

    /// <summary>Nie znaleziono bazy albo sprawozdania - endpoint zwraca 404.</summary>
    public class SprawozdaniaNotFoundException : Exception
    {
        public SprawozdaniaNotFoundException(string message) : base(message) { }
    }

    /// <summary>Niepoprawne dane żądania wykryte dopiero po odczycie (np. id nie jest bilansem) - endpoint zwraca 400.</summary>
    public class SprawozdaniaValidationException : Exception
    {
        public SprawozdaniaValidationException(string message) : base(message) { }
    }

    /// <summary>
    /// Odczyt wyliczonych sprawozdań finansowych (bilans, RZiS) i danych do informacji dodatkowej bezpośrednio SQL-em z baz
    /// Nexo/Rewizor (Nexo_*). WYŁĄCZNIE SELECT, konto DB_READ_USER / DB_READ_PASS, ApplicationIntent=ReadOnly, bez Sfery.
    /// Logika przeniesiona z prototypu NexoBridgeKonsola (Program.SprawozdaniaRaport.cs, --spr-raport) - tam sprawdzona.
    /// Do logów trafiają wyłącznie baza, id, liczby i czasy (nigdy kwoty, teksty zasad rachunkowości, dane firmy).
    ///
    /// Ścieżki złączeń (ModelDanychContainer.*):
    ///   sprawozdania: WyliczoneSprawozdaniaFinansowe2 (+ DefinicjeSprawozdanFinansowych2.Typ: 1 bilans, 2 RZiS; OkresyObrachunkowe)
    ///   wysyłka:      WysylkiWyliczonychSprawozdanFinansowych2 -> WysylkiSprawozdanFinansowych; Wprowadzenie: WysylkiSprawozdanFinansowychWprowadzenia
    ///   kwoty:        WyliczoneWartosciPolSprawozdanFinansowych2 (WartoscDecimal) <- DefinicjePolSprawozdanFinansowych2 (NazwaPolaWysylki);
    ///                 kolumna bieżąca/poprzednia z DefinicjeKolumnSprawozdanFinansowych2.Funkcja
    ///   obroty 010:   PozycjeDokumentowKsiegowych -> GrupyPozycjiDokumentowKsiegowych -> BazoweDokumentyKsiegowe; konto -> KontaKsiegowe ->
    ///                 DefinicjeKontKsiegowych (konto syntetyczne '010', poziom 1)
    ///   firma:        Firmy(MojaFirma) + Podmioty.NIP + KodyPKD + Adresy_AdresPodmiotu -> AdresySzczegoly
    /// </summary>
    public class SprawozdaniaSqlService
    {
        public const int MaxBazy = 400;
        private const int CommandTimeoutSeconds = 60;
        private const string ReadWhat = "sprawozdań";
        private const string ApplicationName = "NexoBridge-Sprawozdania";
        private const string Schema = "ModelDanychContainer.";

        private static readonly Regex ForbiddenSqlRegex = new(
            @"\b(INSERT|UPDATE|DELETE|MERGE|EXEC|EXECUTE|DROP|ALTER|CREATE|TRUNCATE|GRANT|REVOKE|INTO|DBCC|BACKUP|RESTORE|SHUTDOWN|KILL)\b|;",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private sealed class Wyliczone
        {
            public int Id;
            public bool CzyBilans;
            public string Nazwa, DefinicjaNazwa, Odmiana;
            public int DefinicjaId, OkresObrachunkowyId;
            public DateTime? Od, Do, OkresOd, OkresDo, DataWyliczenia;
            public bool Flaga;
            public bool WWysylce;
            public bool PelnyOkres;
        }

        private sealed class RokDane
        {
            public List<Wyliczone> Sprawozdania = new();
            public List<SprawozdaniaLogic.Wysylka> Wysylki = new();
            public SprawozdaniaLogic.Para Para;
        }

        // ------------------------------------------------------------------------------------------------
        // Publiczne API
        // ------------------------------------------------------------------------------------------------

        /// <summary>Nazwa bazy: niepusta, do 128 znaków, bez znaków sterujących, zaczyna się od "Nexo_".</summary>
        public static bool IsValidDatabaseName(string databaseName) => GratyfikantReadOnlyAccess.IsValidDatabaseName(databaseName);

        /// <summary>
        /// Przegląd podanych baz: tylko te, które mają wyliczone bilanse/RZiS kończące się w roku albo dały błąd odczytu.
        /// Baza nieistniejąca na serwerze, o niepoprawnej nazwie albo bez tabel sprawozdań (nie-Rewizor) jest pomijana.
        /// </summary>
        public async Task<SprawozdaniaPrzegladResponse> PrzegladAsync(int rok, IReadOnlyList<string> bazy, CancellationToken cancellationToken)
        {
            var watch = Stopwatch.StartNew();
            var response = new SprawozdaniaPrzegladResponse { Rok = rok };
            GetCredentials(out string server, out string user, out string password);

            Dictionary<string, string> online;
            await using (var master = new SqlConnection(BuildConnectionString(server, user, password, "master")))
            {
                await master.OpenAsync(cancellationToken);
                await EnsureReadOnlyLoginAsync(master, user, cancellationToken);
                var rows = await QueryAsync(master, "SELECT name FROM sys.databases WHERE name LIKE 'Nexo[_]%' AND state = 0", null, cancellationToken);
                online = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in rows)
                {
                    string name = (string)row["name"];
                    if (IsValidDatabaseName(name)) online[name] = name;
                }
            }

            var wybrane = new List<string>();
            var widziane = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string baza in bazy)
            {
                if (!IsValidDatabaseName(baza)) continue;
                if (online.TryGetValue(baza.Trim(), out string canonical) && widziane.Add(canonical)) wybrane.Add(canonical);
            }

            foreach (string canonical in wybrane)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await using var connection = new SqlConnection(BuildConnectionString(server, user, password, canonical));
                    await connection.OpenAsync(cancellationToken);
                    var dane = await LoadRokAsync(connection, rok, cancellationToken);
                    if (dane.Sprawozdania.Count == 0) continue;

                    response.Firmy.Add(new SprawozdaniaPrzegladFirma
                    {
                        Baza = canonical,
                        LiczbaBilansow = dane.Sprawozdania.Count(s => s.CzyBilans),
                        LiczbaRzis = dane.Sprawozdania.Count(s => !s.CzyBilans),
                        DomyslnaPara = ToPara(dane.Para),
                        OdmianaBilansu = dane.Sprawozdania.FirstOrDefault(s => s.Id == dane.Para.BilansId)?.Odmiana,
                        OdmianaRzis = dane.Sprawozdania.FirstOrDefault(s => s.Id == dane.Para.RzisId)?.Odmiana,
                    });
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (SqlException ex) when (ex.Number == 208)
                {
                    // baza bez tabel sprawozdań (nie-Rewizor) - pomijamy
                }
                catch (Exception ex)
                {
                    response.Firmy.Add(new SprawozdaniaPrzegladFirma { Baza = canonical, Blad = ErrorText(ex) });
                    Log.Warning(ex, "Przegląd sprawozdań nie powiódł się (Baza: {Database}, Rok: {Year}): {Message}", canonical, rok, ex.GetBaseException().Message);
                }
            }

            Log.Information("Przegląd sprawozdań za {Year}: baz w żądaniu {Requested}, odczytanych {Checked}, firm w wyniku {Count} ({ElapsedMs} ms)",
                rok, bazy.Count, wybrane.Count, response.Firmy.Count, watch.ElapsedMilliseconds);
            return response;
        }

        /// <summary>Wszystkie wyliczone bilanse i RZiS bazy kończące się w roku + para domyślna.</summary>
        public async Task<SprawozdaniaListaResponse> ListaAsync(string baza, int rok, CancellationToken cancellationToken)
        {
            string canonical = await ResolveAsync(baza, cancellationToken);
            await using var connection = await OpenAsync(canonical, cancellationToken);
            var dane = await LoadRokAsync(connection, rok, cancellationToken);

            var response = new SprawozdaniaListaResponse { Baza = canonical, Rok = rok, DomyslnaPara = ToPara(dane.Para) };
            foreach (var s in dane.Sprawozdania)
            {
                response.Sprawozdania.Add(new SprawozdaniaListaPozycja
                {
                    Id = s.Id,
                    Typ = s.CzyBilans ? SprawozdaniaLogic.TypBilans : SprawozdaniaLogic.TypRzis,
                    Nazwa = s.Nazwa,
                    Definicja = s.DefinicjaNazwa,
                    Odmiana = s.Odmiana,
                    OkresOd = DateText(s.Od),
                    OkresDo = DateText(s.Do),
                    DataWyliczenia = s.DataWyliczenia?.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
                    Flaga = s.Flaga,
                    WWysylce = s.WWysylce,
                });
            }
            return response;
        }

        /// <summary>Kwoty wybranej pary bilans + RZiS, obroty Ma konta 010, dane firmy i zasady rachunkowości.</summary>
        public async Task<SprawozdaniaSzczegolyResponse> SzczegolyAsync(string baza, int rok, int bilansId, int rzisId, CancellationToken cancellationToken)
        {
            var watch = Stopwatch.StartNew();
            string canonical = await ResolveAsync(baza, cancellationToken);
            await using var connection = await OpenAsync(canonical, cancellationToken);
            var dane = await LoadRokAsync(connection, rok, cancellationToken);

            var bilans = Znajdz(dane, bilansId, true);
            var rzis = Znajdz(dane, rzisId, false);

            var response = new SprawozdaniaSzczegolyResponse { Bilans = ToOpis(bilans), Rzis = ToOpis(rzis) };
            var braki = response.Braki;

            bool bilansOk = SprawozdaniaLogic.CzyObslugiwanaOdmiana(true, bilans.Odmiana);
            bool rzisOk = SprawozdaniaLogic.CzyObslugiwanaOdmiana(false, rzis.Odmiana);
            response.Obslugiwane = bilansOk && rzisOk;
            if (!bilansOk) braki.Add("odmiana_bilansu_nieobslugiwana");
            if (!rzisOk) braki.Add("odmiana_rzis_nieobslugiwana");

            foreach (string klucz in SprawozdaniaLogic.BilansKlucze.Concat(SprawozdaniaLogic.BilansKluczeNowe)
                .Concat(SprawozdaniaLogic.RzisKlucze).Concat(SprawozdaniaLogic.RzisKluczeNowe))
            {
                response.Kwoty[klucz] = new SprawozdaniaKwota();
            }
            await WypelnijKwotyAsync(connection, bilans, true, response, cancellationToken);
            await WypelnijKwotyAsync(connection, rzis, false, response, cancellationToken);

            if (bilans.Od != rzis.Od || bilans.Do != rzis.Do) braki.Add("rzis_inny_okres");
            if (!bilans.PelnyOkres || !rzis.PelnyOkres) braki.Add("okres_niepelny");

            await WypelnijSrodkiTrwaleAsync(connection, canonical, bilans, response, cancellationToken);
            await WypelnijZatrudnienieAsync(connection, canonical, rok, response, cancellationToken);

            await WypelnijFirmeIZasadyAsync(connection, dane, bilans, rzis, rok, response, cancellationToken);

            Log.Information("Odczyt szczegółów sprawozdań (Baza: {Database}, Rok: {Year}, Bilans: {BilansId}, RZiS: {RzisId}): obsługiwane {Supported}, braków {Missing}, {ElapsedMs} ms",
                canonical, rok, bilansId, rzisId, response.Obslugiwane, braki.Count, watch.ElapsedMilliseconds);
            return response;
        }

        // ------------------------------------------------------------------------------------------------
        // Połączenie (tylko konto odczytu) - wspólny kod w GratyfikantReadOnlyAccess
        // ------------------------------------------------------------------------------------------------

        private static Exception ConfigurationError(string message) => new SprawozdaniaConfigurationException(message);

        private static void GetCredentials(out string server, out string user, out string password) =>
            GratyfikantReadOnlyAccess.GetCredentials(ConfigurationError, out server, out user, out password);

        private static string BuildConnectionString(string server, string user, string password, string database) =>
            GratyfikantReadOnlyAccess.BuildConnectionString(server, user, password, database, ApplicationName);

        private static Task EnsureReadOnlyLoginAsync(SqlConnection connection, string expectedUser, CancellationToken cancellationToken) =>
            GratyfikantReadOnlyAccess.EnsureReadOnlyLoginAsync(connection, expectedUser, ReadWhat, ConfigurationError, cancellationToken);

        /// <summary>Ustala nazwę bazy z sys.databases (wielkość liter z serwera); 404, gdy bazy nie ma.</summary>
        private static async Task<string> ResolveAsync(string baza, CancellationToken cancellationToken)
        {
            GetCredentials(out string server, out string user, out string password);
            await using var master = new SqlConnection(BuildConnectionString(server, user, password, "master"));
            await master.OpenAsync(cancellationToken);
            await EnsureReadOnlyLoginAsync(master, user, cancellationToken);
            string canonical = await GratyfikantReadOnlyAccess.ResolveDatabaseAsync(master, baza?.Trim(), cancellationToken);
            if (canonical == null) throw new SprawozdaniaNotFoundException("Baza nie istnieje na serwerze albo nie jest dostępna.");
            return canonical;
        }

        private static Task<SqlConnection> OpenAsync(string canonical, CancellationToken cancellationToken) =>
            GratyfikantReadOnlyAccess.OpenReadOnlyConnectionAsync(canonical, ApplicationName, ReadWhat, ConfigurationError, cancellationToken);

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

        // Listy id w IN (...) składane wyłącznie z liczb całkowitych - nie ma w nich tekstu z zewnątrz.
        private static string IdList(IEnumerable<int> ids)
        {
            var list = ids.Distinct().ToList();
            return list.Count == 0 ? "0" : string.Join(",", list);
        }

        private static string ErrorText(Exception ex) => ex.GetBaseException() is SqlException sql
            ? $"Błąd bazy danych podczas odczytu sprawozdań (SQL {sql.Number})."
            : "Nie udało się odczytać sprawozdań z tej bazy (szczegóły w logu serwera).";

        // ------------------------------------------------------------------------------------------------
        // Konwersje
        // ------------------------------------------------------------------------------------------------

        private static string Str(object value)
        {
            string s = value switch { null => null, string str => str.Trim(), _ => Convert.ToString(value, CultureInfo.InvariantCulture) };
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }

        private static int? Int(object value) => value == null ? null : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        private static decimal? Dec(object value) => value == null ? null : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        private static DateTime? Date(object value) => value == null ? null : Convert.ToDateTime(value, CultureInfo.InvariantCulture);
        private static bool? NullableBool(object value) => value == null ? null : Convert.ToBoolean(value, CultureInfo.InvariantCulture);
        private static string DateText(DateTime? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        private static SprawozdaniaPara ToPara(SprawozdaniaLogic.Para para) =>
            para.BilansId != null && para.RzisId != null ? new SprawozdaniaPara { BilansId = para.BilansId.Value, RzisId = para.RzisId.Value } : null;

        private static SprawozdaniaOpis ToOpis(Wyliczone s) => new()
        {
            Id = s.Id, Nazwa = s.Nazwa, Definicja = s.DefinicjaNazwa, Odmiana = s.Odmiana, OkresOd = DateText(s.Od), OkresDo = DateText(s.Do),
        };

        // ------------------------------------------------------------------------------------------------
        // Sprawozdania roku
        // ------------------------------------------------------------------------------------------------

        private static async Task<RokDane> LoadRokAsync(SqlConnection connection, int rok, CancellationToken ct)
        {
            DateTime od = new(rok, 1, 1);
            DateTime @do = od.AddYears(1);
            var dane = new RokDane();

            var rows = await QueryAsync(connection, $@"
                SELECT w.Id, w.Nazwa, w.DefinicjaId, d.Nazwa AS DefNazwa, d.Typ AS DefTyp, w.OkresObrachunkowyId AS Oo, w.DataWyliczenia,
                       w.Okres_DataPoczatkowa AS Od, w.Okres_DataKoncowa AS Dk, w.FlagaWlasna_Id AS FlagaId,
                       o.Okres_DataPoczatkowa AS OoOd, o.Okres_DataKoncowa AS OoDk
                FROM {Schema}WyliczoneSprawozdaniaFinansowe2 w
                JOIN {Schema}DefinicjeSprawozdanFinansowych2 d ON d.Id = w.DefinicjaId
                LEFT JOIN {Schema}OkresyObrachunkowe o ON o.Id = w.OkresObrachunkowyId
                WHERE d.Typ IN (1, 2) AND w.Okres_DataKoncowa >= @od AND w.Okres_DataKoncowa < @do
                ORDER BY w.Id",
                p => { p.AddWithValue("@od", od); p.AddWithValue("@do", @do); }, ct);

            foreach (var r in rows)
            {
                bool czyBilans = Convert.ToInt32(r["DefTyp"], CultureInfo.InvariantCulture) == 1;
                DateTime? sOd = Date(r["Od"]), sDo = Date(r["Dk"]), ooOd = Date(r["OoOd"]), ooDo = Date(r["OoDk"]);
                string definicja = Str(r["DefNazwa"]);
                dane.Sprawozdania.Add(new Wyliczone
                {
                    Id = Convert.ToInt32(r["Id"], CultureInfo.InvariantCulture),
                    CzyBilans = czyBilans,
                    Nazwa = Str(r["Nazwa"]),
                    DefinicjaId = Convert.ToInt32(r["DefinicjaId"], CultureInfo.InvariantCulture),
                    DefinicjaNazwa = definicja,
                    Odmiana = SprawozdaniaLogic.RozpoznajOdmiane(czyBilans, definicja),
                    OkresObrachunkowyId = Convert.ToInt32(r["Oo"], CultureInfo.InvariantCulture),
                    Od = sOd,
                    Do = sDo,
                    OkresOd = ooOd,
                    OkresDo = ooDo,
                    DataWyliczenia = Date(r["DataWyliczenia"]),
                    Flaga = r["FlagaId"] != null,
                    PelnyOkres = sOd != null && sDo != null && ooOd != null && ooDo != null && sOd.Value.Date == ooOd.Value.Date && sDo.Value.Date == ooDo.Value.Date,
                });
            }

            if (dane.Sprawozdania.Count > 0)
            {
                var wysylkaRows = await QueryAsync(connection, $@"
                    SELECT ww.WyliczoneSprawozdanieId AS Wid, w.Id, w.DataSporzadzenia
                    FROM {Schema}WysylkiWyliczonychSprawozdanFinansowych2 ww
                    JOIN {Schema}WysylkiSprawozdanFinansowych w ON w.Id = ww.WysylkaId
                    WHERE ww.WyliczoneSprawozdanieId IN ({IdList(dane.Sprawozdania.Select(s => s.Id))})
                    ORDER BY w.Id, ww.WyliczoneSprawozdanieId", null, ct);
                var wysylki = new Dictionary<int, SprawozdaniaLogic.Wysylka>();
                var wWysylce = new HashSet<int>();
                foreach (var r in wysylkaRows)
                {
                    int wid = Convert.ToInt32(r["Id"], CultureInfo.InvariantCulture);
                    if (!wysylki.TryGetValue(wid, out var w))
                    {
                        w = new SprawozdaniaLogic.Wysylka { Id = wid, DataSporzadzenia = Date(r["DataSporzadzenia"]) ?? DateTime.MinValue };
                        wysylki[wid] = w;
                    }
                    int sid = Convert.ToInt32(r["Wid"], CultureInfo.InvariantCulture);
                    w.WyliczoneIds.Add(sid);
                    wWysylce.Add(sid);
                }
                dane.Wysylki = wysylki.Values.OrderBy(w => w.Id).ToList();
                foreach (var s in dane.Sprawozdania) s.WWysylce = wWysylce.Contains(s.Id);
            }

            dane.Para = SprawozdaniaLogic.WybierzPare(
                dane.Sprawozdania.Select(s => new SprawozdaniaLogic.Kandydat
                {
                    Id = s.Id, CzyBilans = s.CzyBilans, OkresObrachunkowyId = s.OkresObrachunkowyId, PelnyOkres = s.PelnyOkres,
                    Flaga = s.Flaga, DataWyliczenia = s.DataWyliczenia ?? DateTime.MinValue,
                }).ToList(),
                dane.Wysylki);
            return dane;
        }

        private static Wyliczone Znajdz(RokDane dane, int id, bool czyBilans)
        {
            var found = dane.Sprawozdania.FirstOrDefault(s => s.Id == id);
            if (found == null)
            {
                throw new SprawozdaniaNotFoundException($"Nie znaleziono {(czyBilans ? "bilansu" : "rachunku zysków i strat")} o id {id} w tej bazie za wskazany rok.");
            }
            if (found.CzyBilans != czyBilans)
            {
                throw new SprawozdaniaValidationException(
                    $"Sprawozdanie o id {id} nie jest {(czyBilans ? "bilansem" : "rachunkiem zysków i strat")}.");
            }
            return found;
        }

        // ------------------------------------------------------------------------------------------------
        // Kwoty
        // ------------------------------------------------------------------------------------------------

        private static async Task WypelnijKwotyAsync(
            SqlConnection connection, Wyliczone sprawozdanie, bool czyBilans, SprawozdaniaSzczegolyResponse response, CancellationToken ct)
        {
            if (!SprawozdaniaLogic.CzyObslugiwanaOdmiana(czyBilans, sprawozdanie.Odmiana)) return;

            var pola = new List<SprawozdaniaLogic.Pole>();
            foreach (var r in await QueryAsync(connection, $@"
                SELECT p.Id, p.NazwaPolaWysylki AS Kod, p.Kolejnosc
                FROM {Schema}DefinicjePolSprawozdanFinansowych2 p
                WHERE p.DefinicjaSprawozdania_Id = @def",
                p => p.AddWithValue("@def", sprawozdanie.DefinicjaId), ct))
            {
                pola.Add(new SprawozdaniaLogic.Pole
                {
                    Id = Convert.ToInt32(r["Id"], CultureInfo.InvariantCulture),
                    Kod = Str(r["Kod"]) ?? string.Empty,
                    Kolejnosc = Convert.ToInt32(r["Kolejnosc"], CultureInfo.InvariantCulture),
                });
            }

            var role = new Dictionary<int, string>();
            foreach (var r in await QueryAsync(connection, $@"
                SELECT k.Id, k.Funkcja
                FROM {Schema}DefinicjeKolumnSprawozdanFinansowych2 k
                WHERE k.DefinicjaSprawozdania_Id = @def",
                p => p.AddWithValue("@def", sprawozdanie.DefinicjaId), ct))
            {
                role[Convert.ToInt32(r["Id"], CultureInfo.InvariantCulture)] = SprawozdaniaLogic.RolaKolumnyDlaFunkcji((Guid)r["Funkcja"]);
            }
            if (!role.Values.Contains(SprawozdaniaLogic.RolaBiezacy)) response.Braki.Add(czyBilans ? "bilans_brak_kolumny_biezacej" : "rzis_brak_kolumny_biezacej");

            var potrzebneKody = SprawozdaniaLogic.WszystkieKody(czyBilans, sprawozdanie.Odmiana);
            var poleIds = pola.Where(p => potrzebneKody.Contains(p.Kod)).Select(p => p.Id).ToList();

            var wartosci = new Dictionary<(int PoleId, string Rola), decimal?>();
            if (poleIds.Count > 0)
            {
                foreach (var r in await QueryAsync(connection, $@"
                    SELECT v.PoleId, v.KolumnaId, v.WartoscDecimal
                    FROM {Schema}WyliczoneWartosciPolSprawozdanFinansowych2 v
                    WHERE v.SprawozdanieId = @sid AND v.PoleId IN ({IdList(poleIds)})",
                    p => p.AddWithValue("@sid", sprawozdanie.Id), ct))
                {
                    if (!role.TryGetValue(Convert.ToInt32(r["KolumnaId"], CultureInfo.InvariantCulture), out string rola) || rola == SprawozdaniaLogic.RolaNieznana) continue;
                    wartosci[(Convert.ToInt32(r["PoleId"], CultureInfo.InvariantCulture), rola)] = Dec(r["WartoscDecimal"]);
                }
            }

            foreach (var (klucz, kwota) in SprawozdaniaLogic.WyliczKwoty(czyBilans, sprawozdanie.Odmiana, pola, wartosci))
            {
                response.Kwoty[klucz] = new SprawozdaniaKwota { Biezacy = kwota.Biezacy, Poprzedni = kwota.Poprzedni };
                // nowe pozycje: brak kodu w odmianie (np. RZiS kalkulacyjny) to nie "brak danych" - tylko null
                bool nowa = czyBilans ? SprawozdaniaLogic.BilansKluczeNowe.Contains(klucz) : SprawozdaniaLogic.RzisKluczeNowe.Contains(klucz);
                bool wOdmianie = !nowa || (SprawozdaniaLogic.KodyPozycjiNowe(czyBilans, sprawozdanie.Odmiana)?.ContainsKey(klucz) ?? false);
                if (kwota.Biezacy == null && wOdmianie) response.Braki.Add("brak_kwoty_" + klucz);
            }
        }

        /// <summary>Zapisy kont syntetycznych o podanych numerach (z analitykami) w okresie obrachunkowym bilansu do końca okresu,
        /// zagregowane po typie dokumentu, miesiącu 13 i tym, czy data zapisu jest w okresie sprawozdania.</summary>
        private static async Task<SprawozdaniaLogic.WynikKonta> KontoAsync(SqlConnection connection, Wyliczone bilans, string[] numery, CancellationToken ct)
        {
            if (bilans.Od == null || bilans.Do == null) throw new InvalidOperationException("Bilans bez okresu.");
            // numery pochodzą ze stałych w SprawozdaniaLogic (nie z żądania)
            string numeryIn = string.Join(",", numery.Select(n => "N'" + n + "'"));
            var rows = await QueryAsync(connection, $@"
                SELECT b.Typ AS DokTyp, b.TrzynastyMiesiac AS T13, CASE WHEN b.DataZapisu >= @od THEN 1 ELSE 0 END AS WOkresie,
                       SUM(ISNULL(p.KwotaWinienWWalucieBazowej, ISNULL(p.KwotaWinien, 0))) AS Wn,
                       SUM(ISNULL(p.KwotaMaWWalucieBazowej, ISNULL(p.KwotaMa, 0))) AS Ma
                FROM {Schema}PozycjeDokumentowKsiegowych p
                JOIN {Schema}GrupyPozycjiDokumentowKsiegowych g ON g.Id = p.Grupa_Id
                JOIN {Schema}BazoweDokumentyKsiegowe b ON b.Id = g.DokumentKsiegowy_Id
                JOIN {Schema}KontaKsiegowe k ON k.Id = p.Konto_Id
                JOIN {Schema}DefinicjeKontKsiegowych d ON d.Id = k.Definicja_Id
                JOIN {Schema}DefinicjeKontKsiegowych s ON s.Id = ISNULL(d.KontoSyntetyczne_Id, d.Id)
                WHERE s.Numer IN ({numeryIn}) AND s.Poziom = 1 AND b.OkresObrachunkowy_Id = @oo AND b.DataZapisu < @do
                GROUP BY b.Typ, b.TrzynastyMiesiac, CASE WHEN b.DataZapisu >= @od THEN 1 ELSE 0 END",
                p =>
                {
                    p.AddWithValue("@oo", bilans.OkresObrachunkowyId);
                    p.AddWithValue("@od", bilans.Od.Value.Date);
                    p.AddWithValue("@do", bilans.Do.Value.Date.AddDays(1));
                }, ct);

            return SprawozdaniaLogic.LiczKonto(rows.Select(r => new SprawozdaniaLogic.ZapisKonta
            {
                Typ = Convert.ToInt32(r["DokTyp"], CultureInfo.InvariantCulture),
                TrzynastyMiesiac = r["T13"] != null && Convert.ToBoolean(r["T13"], CultureInfo.InvariantCulture),
                WOkresie = Convert.ToInt32(r["WOkresie"], CultureInfo.InvariantCulture) == 1,
                Wn = Dec(r["Wn"]) ?? 0m,
                Ma = Dec(r["Ma"]) ?? 0m,
            }).ToList());
        }

        /// <summary>Obroty Wn/Ma kont 010/011 w roku oraz salda 010/011 (brutto) i 070/071 (umorzenie) na koniec okresu bilansu.
        /// Numery kont zależą od planu kont bazy (010 albo 011, 070 albo 071). Brak zapisów na kontach = null + kod braku.</summary>
        private static async Task WypelnijSrodkiTrwaleAsync(
            SqlConnection connection, string baza, Wyliczone bilans, SprawozdaniaSzczegolyResponse response, CancellationToken ct)
        {
            try
            {
                var st = await KontoAsync(connection, bilans, SprawozdaniaLogic.KontaSrodkowTrwalych, ct);
                response.ObrotyMa010 = st.ObrotyMa;
                response.ObrotyWn010 = st.ObrotyWn;
                if (st.SaZapisy) response.SrodkiTrwaleBrutto = st.Saldo; else response.Braki.Add("brak_srodkow_trwalych_brutto");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                response.Braki.Add("brak_obrotow_010");
                Log.Warning(ex, "Odczyt kont środków trwałych nie powiódł się (Baza: {Database}, Bilans: {Id}): {Message}", baza, bilans.Id, ex.GetBaseException().Message);
            }

            try
            {
                var um = await KontoAsync(connection, bilans, SprawozdaniaLogic.KontaUmorzenia, ct);
                if (um.SaZapisy) response.UmorzenieSrodkowTrwalych = -um.Saldo; else response.Braki.Add("brak_umorzenia_srodkow_trwalych");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                response.Braki.Add("brak_umorzenia_srodkow_trwalych");
                Log.Warning(ex, "Odczyt kont umorzenia nie powiódł się (Baza: {Database}, Bilans: {Id}): {Message}", baza, bilans.Id, ex.GetBaseException().Message);
            }
        }

        /// <summary>Zatrudnienie średnioroczne z Gratyfikanta (umowy o pracę Typ=1 + kalendarz etatu); metoda w SprawozdaniaLogic.
        /// Baza bez tabel Gratyfikanta albo bez umów o pracę = null + brak_zatrudnienia; błąd odczytu = blad_zatrudnienia.</summary>
        private static async Task WypelnijZatrudnienieAsync(
            SqlConnection connection, string baza, int rok, SprawozdaniaSzczegolyResponse response, CancellationToken ct)
        {
            try
            {
                // Tylko ciągi (umowa główna + aneksy), w których jakakolwiek umowa może obowiązywać w roku sprawozdania; cały ciąg
                // zostaje (umowa główna potrzebna jest do wyboru aneksu i do etatu, gdy aneks nie ma własnego wiersza kalendarza).
                var umowyRows = await QueryAsync(connection, $@"
                    SELECT u.Id, u.JestRozwiazana, u.DataRozwiazania, u.PierwszyDzienObowiazywania, u.OstatniDzienObowiazywania,
                           g.UmowaGlowna_Id
                    FROM {Schema}UmowyPracownicze u
                    JOIN {Schema}UmowyPracownicze_UmowaPracowniczaGr g ON g.Id = u.Id
                    WHERE u.Typ = 1 AND ISNULL(g.UmowaGlowna_Id, u.Id) IN (
                        SELECT ISNULL(g2.UmowaGlowna_Id, u2.Id)
                        FROM {Schema}UmowyPracownicze u2
                        JOIN {Schema}UmowyPracownicze_UmowaPracowniczaGr g2 ON g2.Id = u2.Id
                        WHERE u2.Typ = 1 AND u2.PierwszyDzienObowiazywania <= @koniec
                          AND (u2.OstatniDzienObowiazywania IS NULL OR u2.OstatniDzienObowiazywania >= @poczatek))",
                    p =>
                    {
                        p.AddWithValue("@poczatek", new DateTime(rok, 1, 1));
                        p.AddWithValue("@koniec", new DateTime(rok, 12, 31));
                    }, ct);
                if (umowyRows.Count == 0)
                {
                    response.Braki.Add("brak_zatrudnienia");
                    return;
                }

                var etatyRows = await QueryAsync(connection, $@"
                    SELECT k.UmowaPracownicza_Id, k.DataOd, k.Lp, w.Licznik, w.Mianownik
                    FROM {Schema}KalendarzeWUmowiePracowniczej k
                    JOIN {Schema}WymiaryZatrudnien w ON w.Id = k.WymiarZatrudnienia_Id
                    WHERE k.UmowaPracownicza_Id IN ({IdList(umowyRows.Select(r => Convert.ToInt32(r["Id"], CultureInfo.InvariantCulture)))})", null, ct);

                var umowy = umowyRows.Select(r => new SprawozdaniaLogic.UmowaPracy
                {
                    Id = Convert.ToInt32(r["Id"], CultureInfo.InvariantCulture),
                    UmowaGlownaId = Int(r["UmowaGlowna_Id"]),
                    PierwszyDzien = Date(r["PierwszyDzienObowiazywania"]),
                    OstatniDzien = Date(r["OstatniDzienObowiazywania"]),
                    Rozwiazana = r["JestRozwiazana"] != null && Convert.ToBoolean(r["JestRozwiazana"], CultureInfo.InvariantCulture),
                    DataRozwiazania = Date(r["DataRozwiazania"]),
                }).ToList();
                var etaty = etatyRows.Where(r => r["DataOd"] != null).Select(r => new SprawozdaniaLogic.EtatUmowy
                {
                    UmowaId = Convert.ToInt32(r["UmowaPracownicza_Id"], CultureInfo.InvariantCulture),
                    DataOd = Date(r["DataOd"]).Value,
                    Lp = Int(r["Lp"]) ?? 0,
                    Licznik = Dec(r["Licznik"]) ?? 0m,
                    Mianownik = Dec(r["Mianownik"]) ?? 1m,
                }).ToList();
                response.ZatrudnienieSrednioroczne = SprawozdaniaLogic.ZatrudnienieSrednioroczne(rok, umowy, etaty);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                response.Braki.Add("brak_zatrudnienia"); // baza bez tabel Gratyfikanta
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                response.Braki.Add("blad_zatrudnienia");
                Log.Warning(ex, "Odczyt zatrudnienia nie powiódł się (Baza: {Database}, Rok: {Year}): {Message}", baza, rok, ex.GetBaseException().Message);
            }
        }

        // ------------------------------------------------------------------------------------------------
        // Firma i zasady rachunkowości
        // ------------------------------------------------------------------------------------------------

        private static async Task WypelnijFirmeIZasadyAsync(
            SqlConnection connection, RokDane dane, Wyliczone bilans, Wyliczone rzis, int rok, SprawozdaniaSzczegolyResponse response, CancellationToken ct)
        {
            var braki = response.Braki;

            // Wprowadzenie: z wysyłki zawierającej wybrane sprawozdania (najlepiej oba, najnowsza) > najnowsze za rok > najnowsze w ogóle.
            var wprowadzenia = await QueryAsync(connection, $@"
                SELECT w.Id, w.Wysylka_Id AS WysylkaId, w.Okres_DataKoncowa AS Dk, w.NazwaFirmy,
                       w.AdresPolskiUlica AS Ulica, w.AdresPolskiNrDomu AS NrDomu, w.AdresPolskiNrLokalu AS NrLokalu,
                       w.AdresPolskiKodPocztowy AS Kod, w.AdresPolskiMiejscowosc AS Miejscowosc, w.NumerKRS, w.NumerNIP,
                       w.CzasTrwaniaDzialalnosciJednostkiOd AS CzasOd, w.CzasTrwaniaDzialalnosciJednostkiDo AS CzasDo,
                       w.CzasTrwaniaDzialalnosciJednostkiDoOpis AS CzasOpis, w.ZalozenieKontynuacji2 AS Kont2,
                       w.FormaPrawna, w.InnaFormaPrawna,
                       w.ZasadyRachunkowosciOmowienie, w.ZasadyRachunkowosciMetodaWyceny, w.ZasadyRachunkowosciUstalenieWyniku,
                       w.ZasadyRachunkowosciUstalenieSposobuSporzadzenia, w.ZastosowaneUproszczeniaDlaJednostkiMalej,
                       w.WskazanieZastosowanychZasadRachunkowosciPrzewidzianychDlaJednostekMikro,
                       w.OpisOkolicznosciWskazujacychNaZagrozenieKontynuowaniaDzialalnosci
                FROM {Schema}WysylkiSprawozdanFinansowychWprowadzenia w
                ORDER BY w.Id DESC", null, ct);

            var wysylkaPary = dane.Wysylki
                .Where(w => w.WyliczoneIds.Contains(bilans.Id) || w.WyliczoneIds.Contains(rzis.Id))
                .OrderByDescending(w => w.WyliczoneIds.Contains(bilans.Id) && w.WyliczoneIds.Contains(rzis.Id))
                .ThenByDescending(w => w.DataSporzadzenia).ThenByDescending(w => w.Id)
                .FirstOrDefault();

            Dictionary<string, object> chosen = null;
            if (wysylkaPary != null) chosen = wprowadzenia.FirstOrDefault(w => Int(w["WysylkaId"]) == wysylkaPary.Id);
            chosen ??= wprowadzenia.FirstOrDefault(w => Date(w["Dk"])?.Year == rok);
            if (chosen == null && wprowadzenia.Count > 0)
            {
                chosen = wprowadzenia[0];
                braki.Add("wprowadzenie_inny_rok");
            }
            if (chosen == null) braki.Add("brak_wprowadzenia");

            // Własna firma (MojaFirma) - uzupełnia to, czego brakuje we Wprowadzeniu.
            var firmy = await QueryAsync(connection, $@"
                SELECT f.Id, f.Nazwa, f.REGON, f.KRS, f.Firma_Podmiot_Id AS PodmiotId, p.NIP
                FROM {Schema}Firmy f
                LEFT JOIN {Schema}Podmioty p ON p.Id = f.Firma_Podmiot_Id
                WHERE f.__MdmDiscriminator__ = 'MojaFirma'
                ORDER BY f.Id", null, ct);
            var mojaFirma = firmy.FirstOrDefault();
            if (mojaFirma == null) braki.Add("brak_firmy");

            Dictionary<string, object> adres = null;
            var pkdFirmy = new List<string>();
            if (mojaFirma != null)
            {
                int? podmiotId = Int(mojaFirma["PodmiotId"]);
                if (podmiotId != null)
                {
                    var adresy = await QueryAsync(connection, $@"
                        SELECT ap.Id AS ApId, ta.Nazwa AS Typ, s.Ulica, s.NrDomu, s.NrLokalu, s.KodPocztowy, s.Miejscowosc
                        FROM {Schema}Adresy_AdresPodmiotu ap
                        JOIN {Schema}Adresy a ON a.Id = ap.Id
                        JOIN {Schema}TypyAdresow ta ON ta.Id = a.TypAdresu_Id
                        OUTER APPLY (SELECT TOP 1 x.Ulica, x.NrDomu, x.NrLokalu, x.KodPocztowy, x.Miejscowosc
                                     FROM {Schema}AdresySzczegoly x WHERE x.Adres_Id = a.Id ORDER BY x.Id DESC) s
                        WHERE ap.Podmiot_Id = @pid
                        ORDER BY ap.Id DESC",
                        p => p.AddWithValue("@pid", podmiotId.Value), ct);
                    adres = adresy.FirstOrDefault(a => string.Equals(Str(a["Typ"]), "główny", StringComparison.OrdinalIgnoreCase)) ?? adresy.FirstOrDefault();
                }

                var pkd = await QueryAsync(connection, $@"
                    SELECT k.Kod FROM {Schema}KodyPKD k WHERE k.Firma_Id = @id ORDER BY k.Id",
                    p => p.AddWithValue("@id", Convert.ToInt32(mojaFirma["Id"], CultureInfo.InvariantCulture)), ct);
                pkdFirmy = pkd.Select(k => Str(k["Kod"])).Where(k => k != null).ToList();
            }

            var pkdWprowadzenia = new List<string>();
            string regonMetryki = null;
            if (chosen != null)
            {
                var pkd = await QueryAsync(connection, $@"
                    SELECT k.Kod FROM {Schema}WysylkiSprawozdanFinansowychWprowadzeniaKodyPKD k
                    WHERE k.WprowadzenieId = @id ORDER BY k.Id",
                    p => p.AddWithValue("@id", Convert.ToInt32(chosen["Id"], CultureInfo.InvariantCulture)), ct);
                pkdWprowadzenia = pkd.Select(k => Str(k["Kod"])).Where(k => k != null).ToList();

                int? wysylkaId = Int(chosen["WysylkaId"]);
                if (wysylkaId != null)
                {
                    var metryka = await QueryAsync(connection, $@"
                        SELECT w.WysylkaElektronicznaMetrykaREGON AS Regon FROM {Schema}WysylkiSprawozdanFinansowych w WHERE w.Id = @id",
                        p => p.AddWithValue("@id", wysylkaId.Value), ct);
                    regonMetryki = Str(metryka.FirstOrDefault()?["Regon"]);
                }
            }

            if (chosen != null || mojaFirma != null)
            {
                string W(string key) => chosen == null ? null : Str(chosen[key]);
                string F(string key) => mojaFirma == null ? null : Str(mojaFirma[key]);
                string A(string key) => adres == null ? null : Str(adres[key]);

                int? forma = chosen == null ? null : Int(chosen["FormaPrawna"]);
                var firma = new SprawozdaniaFirma
                {
                    Nazwa = W("NazwaFirmy") ?? F("Nazwa"),
                    Ulica = W("Ulica") ?? A("Ulica"),
                    NrDomu = W("NrDomu") ?? A("NrDomu"),
                    NrLokalu = W("NrLokalu") ?? A("NrLokalu"),
                    KodPocztowy = W("Kod") ?? A("KodPocztowy"),
                    Miejscowosc = W("Miejscowosc") ?? A("Miejscowosc"),
                    Nip = W("NumerNIP") ?? F("NIP"),
                    Krs = W("NumerKRS") ?? F("KRS"),
                    Regon = regonMetryki ?? F("REGON"),
                    Pkd = pkdWprowadzenia.Count > 0 ? pkdWprowadzenia : pkdFirmy,
                    CzasTrwaniaOd = chosen == null ? null : DateText(Date(chosen["CzasOd"])),
                    CzasTrwaniaDo = chosen == null ? null : DateText(Date(chosen["CzasDo"])),
                    CzasTrwaniaOpis = W("CzasOpis"),
                    FormaPrawna = forma != null ? forma.Value.ToString(CultureInfo.InvariantCulture) : W("InnaFormaPrawna"),
                };
                response.Firma = firma;

                if (firma.Nip == null) braki.Add("brak_nip");
                if (firma.Krs == null) braki.Add("brak_krs");
                if (firma.Regon == null) braki.Add("brak_regon");
                if (firma.Pkd.Count == 0) braki.Add("brak_pkd");
                if (firma.Miejscowosc == null || firma.Ulica == null) braki.Add("brak_adresu");
            }

            if (chosen != null)
            {
                var zasady = new SprawozdaniaZasady
                {
                    Omowienie = Tekst(chosen, "ZasadyRachunkowosciOmowienie"),
                    MetodaWyceny = Tekst(chosen, "ZasadyRachunkowosciMetodaWyceny"),
                    UstalenieWyniku = Tekst(chosen, "ZasadyRachunkowosciUstalenieWyniku"),
                    SposobSporzadzenia = Tekst(chosen, "ZasadyRachunkowosciUstalenieSposobuSporzadzenia"),
                    UproszczeniaMala = Tekst(chosen, "ZastosowaneUproszczeniaDlaJednostkiMalej"),
                    ZasadyMikro = Tekst(chosen, "WskazanieZastosowanychZasadRachunkowosciPrzewidzianychDlaJednostekMikro"),
                    OpisZagrozenia = Tekst(chosen, "OpisOkolicznosciWskazujacychNaZagrozenieKontynuowaniaDzialalnosci"),
                };
                zasady.KontynuacjaZagrozona = SprawozdaniaLogic.KontynuacjaZagrozona(NullableBool(chosen["Kont2"]), zasady.OpisZagrozenia);
                response.Zasady = zasady;
                if (zasady.Omowienie == null && zasady.MetodaWyceny == null && zasady.UstalenieWyniku == null && zasady.SposobSporzadzenia == null)
                {
                    braki.Add("brak_zasad");
                }
            }
        }

        private static string Tekst(Dictionary<string, object> row, string key) => Str(row[key]);
    }
}
