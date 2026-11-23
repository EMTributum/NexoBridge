using InsERT.Moria.Kadry.Duze;
using InsERT.Moria.Kadry.Duze.Ked_zla.Schemas;
using Microsoft.Data.SqlClient;
using NexoBridge.Models;
using Serilog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace NexoBridge.Services
{
    /// <summary>Brak DB_SERVER / DB_READ_USER / DB_READ_PASS albo konto odczytu ma uprawnienia administratora - endpoint zwraca 503.</summary>
    public class KadryEzlaConfigurationException : Exception
    {
        public KadryEzlaConfigurationException(string message) : base(message) { }
    }

    /// <summary>Baza nie istnieje albo jest niedostępna - endpoint zwraca 404.</summary>
    public class KadryEzlaNotFoundException : Exception
    {
        public KadryEzlaNotFoundException(string message) : base(message) { }
    }

    /// <summary>Wywołanie usługi ZUS (jedna próba logowania). Wydzielone, żeby testy nie łączyły się z prawdziwym ZUS.</summary>
    public interface IEzlaZusGateway
    {
        EzlaZusOdpowiedz PobierzRaporty(DateTime dataOd, string login, string haslo, string nip);
    }

    /// <summary>Prawdziwa usługa ZUS platnikRaportyZla przez EZLALoader z bibliotek nexo. Zwracany przez loader DescriptiveBoolean
    /// bywa "OK" także przy błędzie ZUS, dlatego status czytamy wyłącznie z RaportyResponse.kod / opis.</summary>
    public sealed class EzlaZusGateway : IEzlaZusGateway
    {
        public EzlaZusOdpowiedz PobierzRaporty(DateTime dataOd, string login, string haslo, string nip)
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "nexobridge-ezla-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tempDir);
                var loader = new EZLALoader { KatalogTymczasowy = tempDir };
                try
                {
                    loader.PobierzRaporty(dataOd, login, haslo, nip);
                }
                catch (Exception ex)
                {
                    // Treść wyjątku może zawierać dane logowania - zwracamy tylko typ.
                    return new EzlaZusOdpowiedz { WyjatekTyp = ex.GetType().Name };
                }

                var response = loader.RaportyResponse;
                if (response == null) return new EzlaZusOdpowiedz();
                var result = new EzlaZusOdpowiedz { Kod = response.kod, Opis = response.opis };
                foreach (var raport in response.raporty ?? Array.Empty<InsERT.Moria.Kadry.EZLAService.Raport>())
                {
                    if (raport?.zawartosc == null) continue;
                    result.Raporty.Add(new EzlaZusRaportPaczka { DataWygenerowania = raport.dataWygenerowania, Zawartosc = raport.zawartosc });
                }
                return result;
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { /* sprzątanie best-effort */ }
        }
    }

    /// <summary>Ładuje schematy XSD e-ZLA z Xsd.pak (jak FileLoader nexo, ale bez rejestracji ścieżek PathInfo).
    /// Xsd.pak leży w NexoDLLs\ obok bibliotek nexo (kopiowany razem z nimi do katalogu wyjściowego i publikacji).</summary>
    internal sealed class EzlaFileLoader : InsERT.Mox.ResourceFiles.IFileLoader
    {
        private readonly InsERT.Mox.ResourceFiles.IPakFileLoader _pak;

        public EzlaFileLoader(InsERT.Mox.ResourceFiles.IPakFileLoader pak) => _pak = pak;

        private string Znajdz(string name)
        {
            if (_pak.Contains(name)) return name;
            string shortName = Path.GetFileName(name.Replace('/', Path.DirectorySeparatorChar));
            return _pak.GetFileNames("*").FirstOrDefault(n => n.EndsWith(shortName, StringComparison.OrdinalIgnoreCase));
        }

        public bool FileExist(string filename) => File.Exists(filename) || Znajdz(filename) != null;

        public Stream LoadFile(string filename)
        {
            if (File.Exists(filename)) return File.OpenRead(filename);
            string found = Znajdz(filename);
            return found == null ? null : _pak.LoadFile(found);
        }
    }

    /// <summary>Otwiera pojedynczą paczkę ZIP raportu e-ZLA (RaportyEZLAReader + schematy z Xsd.pak). Tylko odczyt pliku.</summary>
    public static class EzlaReportReader
    {
        public static raportEzla Parse(byte[] zip, string hasloDoPlikow)
        {
            string tempFile = Path.Combine(Path.GetTempPath(), "nexobridge-ezla-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                File.WriteAllBytes(tempFile, zip);
                var pak = new InsERT.Mox.ResourceFiles.PakFileLoader(false);
                if (!RegisterPak(pak, "Xsd.pak")) throw new FileNotFoundException("Brak Xsd.pak (schematy e-ZLA) w katalogu NexoDLLs.");
                RegisterPak(pak, "Xml.pak");
                var reader = new RaportyEZLAReader(new EzlaFileLoader(pak));
                reader.Initialize(tempFile, string.IsNullOrEmpty(hasloDoPlikow) ? null : hasloDoPlikow);
                if (reader.Raport == null)
                {
                    throw new InvalidOperationException("Odczyt paczki nie zwrócił raportu (zły format albo hasło do plików).");
                }
                return reader.Raport;
            }
            finally
            {
                try { File.Delete(tempFile); } catch { /* best-effort */ }
            }
        }

        private static bool RegisterPak(InsERT.Mox.ResourceFiles.PakFileLoader pak, string fileName)
        {
            foreach (string path in new[] { Path.Combine(AppContext.BaseDirectory, "NexoDLLs", fileName), Path.Combine(AppContext.BaseDirectory, fileName) })
            {
                if (File.Exists(path))
                {
                    pak.RegisterPak(path);
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Pobieranie zwolnień lekarskich e-ZLA z ZUS dla jednej bazy Gratyfikanta - TYLKO PODGLĄD (nic nie tworzy w Gratyfikancie,
    /// bez Sfery). Baza klienta jest czytana wyłącznie SELECT-em na koncie DB_READ_USER (ApplicationIntent=ReadOnly):
    /// dane logowania PUE (ModelDanychContainer.ParametryImportuEZLA: Login, Haslo, HasloDoPlikow), NIP firmy
    /// (Firmy.__MdmDiscriminator__='MojaFirma' + Podmioty) i dopasowanie PESEL -> pracownik (Osoby.PESEL -> Pracownicy -> PracownicyGr).
    /// Loginu i haseł nie logujemy ani nie zwracamy (tylko skrót loginu). Kodów chorób nie czytamy do modelu.
    /// Jedna próba logowania do ZUS na wywołanie; wywołania są szeregowane (jedno konto biura dla ok. 18 firm - ryzyko blokady).
    /// </summary>
    public class KadryEzlaService
    {
        private const string ReadWhat = "danych e-ZLA";
        private const string ApplicationName = "NexoBridge-KadryEzla";
        private const int CommandTimeoutSeconds = 60;
        private const int PeselChunkSize = 500;
        private static readonly TimeSpan ZusTimeout = TimeSpan.FromMinutes(3);
        private static readonly SemaphoreSlim ZusGate = new(1, 1);

        private readonly IEzlaZusGateway _gateway;
        private readonly Func<byte[], string, raportEzla> _parser;

        public KadryEzlaService() : this(new EzlaZusGateway(), EzlaReportReader.Parse) { }

        internal KadryEzlaService(IEzlaZusGateway gateway, Func<byte[], string, raportEzla> parser)
        {
            _gateway = gateway;
            _parser = parser;
        }

        public static bool IsValidDatabaseName(string databaseName) => GratyfikantReadOnlyAccess.IsValidDatabaseName(databaseName);

        private static Exception ConfigError(string message) => new KadryEzlaConfigurationException(message);

        internal sealed class EzlaCredentials
        {
            public string Login, Haslo, HasloDoPlikow, Nip;
        }

        public async Task<KadryEzlaPobierzResponse> PobierzAsync(
            string databaseName, DateTime? requestedFrom, IReadOnlyCollection<string> skipLoginHashes, CancellationToken cancellationToken)
        {
            string canonical;
            GratyfikantReadOnlyAccess.GetCredentials(ConfigError, out string server, out string user, out string password);
            await using (var master = new SqlConnection(GratyfikantReadOnlyAccess.BuildConnectionString(server, user, password, "master", ApplicationName)))
            {
                await master.OpenAsync(cancellationToken);
                await GratyfikantReadOnlyAccess.EnsureReadOnlyLoginAsync(master, user, ReadWhat, ConfigError, cancellationToken);
                canonical = await GratyfikantReadOnlyAccess.ResolveDatabaseAsync(master, databaseName?.Trim(), cancellationToken);
            }

            if (canonical == null)
            {
                throw new KadryEzlaNotFoundException("Baza nie istnieje na serwerze albo nie jest dostępna.");
            }

            DateTime dateFrom = KadryEzlaMapper.ResolveDateFrom(requestedFrom, DateTime.Today);
            await using var connection = await GratyfikantReadOnlyAccess.OpenReadOnlyConnectionAsync(canonical, ApplicationName, ReadWhat, ConfigError, cancellationToken);
            var creds = await ReadCredentialsAsync(connection, cancellationToken);
            string loginHash = KadryEzlaMapper.HashLogin(creds.Login);

            if (string.IsNullOrWhiteSpace(creds.Login) || string.IsNullOrEmpty(creds.Haslo))
            {
                return new KadryEzlaPobierzResponse
                {
                    DatabaseName = canonical,
                    Nip = creds.Nip,
                    LoginHash = loginHash,
                    DateFrom = dateFrom.ToString("yyyy-MM-dd"),
                    LoginStatus = KadryEzlaLoginStatus.NoCredentials,
                    Message = "Brak loginu lub hasła PUE w Gratyfikancie (Absencje - Wczytaj zaświadczenia lekarskie - parametry).",
                };
            }

            if (string.IsNullOrWhiteSpace(creds.Nip))
            {
                return new KadryEzlaPobierzResponse
                {
                    DatabaseName = canonical,
                    LoginHash = loginHash,
                    DateFrom = dateFrom.ToString("yyyy-MM-dd"),
                    LoginStatus = KadryEzlaLoginStatus.Error,
                    Message = "Brak NIP-u własnej firmy w bazie Gratyfikanta.",
                };
            }

            if (KadryEzlaMapper.ShouldSkipLogin(loginHash, skipLoginHashes))
            {
                return new KadryEzlaPobierzResponse
                {
                    DatabaseName = canonical,
                    Nip = creds.Nip,
                    LoginHash = loginHash,
                    DateFrom = dateFrom.ToString("yyyy-MM-dd"),
                    LoginStatus = KadryEzlaLoginStatus.Skipped,
                    Message = "Pominięto - to samo konto PUE zostało odrzucone przez ZUS w tym przebiegu (ochrona przed blokadą konta).",
                };
            }

            var watch = Stopwatch.StartNew();
            var zus = await CallZusAsync(dateFrom, creds, cancellationToken);
            var response = KadryEzlaMapper.BuildResponse(canonical, creds.Nip, loginHash, dateFrom, zus, zip => _parser(zip, creds.HasloDoPlikow));

            if (response.Leaves.Count > 0)
            {
                await MatchEmployeesAsync(connection, response.Leaves, cancellationToken);
            }

            // Bez danych osobowych: baza, status, kod ZUS, liczby, czas.
            Log.Information(
                "Pobranie e-ZLA (Baza: {Database}, od {DateFrom}): status {Status}, kod ZUS {ZusCode}, raportów {Reports}, zwolnień {Leaves}, anulowań {Cancellations}, bez pracownika {Unmatched}, {ElapsedMs} ms",
                canonical, response.DateFrom, response.LoginStatus, response.ZusCode ?? "-", response.Reports.Count, response.Leaves.Count,
                response.Cancellations.Count, response.Leaves.Count(l => l.EmployeeId == null), watch.ElapsedMilliseconds);
            return response;
        }

        private async Task<EzlaZusOdpowiedz> CallZusAsync(DateTime dateFrom, EzlaCredentials creds, CancellationToken cancellationToken)
        {
            await ZusGate.WaitAsync(cancellationToken);
            try
            {
                var call = Task.Run(() => _gateway.PobierzRaporty(dateFrom, creds.Login, creds.Haslo, creds.Nip));
                try
                {
                    return await call.WaitAsync(ZusTimeout, cancellationToken);
                }
                catch (TimeoutException)
                {
                    return new EzlaZusOdpowiedz { WyjatekTyp = nameof(TimeoutException) };
                }
            }
            finally
            {
                ZusGate.Release();
            }
        }

        internal static async Task<EzlaCredentials> ReadCredentialsAsync(SqlConnection connection, CancellationToken cancellationToken)
        {
            var creds = new EzlaCredentials();
            await using (var cmd = new SqlCommand(
                "SELECT TOP (1) Login, Haslo, HasloDoPlikow FROM ModelDanychContainer.ParametryImportuEZLA ORDER BY Id", connection)
            { CommandTimeout = CommandTimeoutSeconds })
            await using (var r = await cmd.ExecuteReaderAsync(cancellationToken))
            {
                if (await r.ReadAsync(cancellationToken))
                {
                    creds.Login = r.IsDBNull(0) ? null : r.GetString(0);
                    creds.Haslo = r.IsDBNull(1) ? null : r.GetString(1);
                    creds.HasloDoPlikow = r.IsDBNull(2) ? null : r.GetString(2);
                }
            }

            await using (var cmd = new SqlCommand(@"
                SELECT TOP (1) p.NIP
                FROM ModelDanychContainer.Firmy f
                JOIN ModelDanychContainer.Podmioty p ON p.Id = f.Firma_Podmiot_Id
                WHERE f.__MdmDiscriminator__ = 'MojaFirma'
                ORDER BY f.Id", connection)
            { CommandTimeout = CommandTimeoutSeconds })
            await using (var r = await cmd.ExecuteReaderAsync(cancellationToken))
            {
                if (await r.ReadAsync(cancellationToken) && !r.IsDBNull(0))
                {
                    creds.Nip = new string(r.GetString(0).Where(char.IsDigit).ToArray());
                }
            }

            return creds;
        }

        /// <summary>Dopasowuje PESEL do pracownika (PracownicyGr.Id, imię, nazwisko). Przy kilku trafieniach bierze najmniejsze id.</summary>
        internal static async Task MatchEmployeesAsync(SqlConnection connection, List<KadryEzlaLeave> leaves, CancellationToken cancellationToken)
        {
            var pesels = leaves.Select(l => l.Pesel).Where(p => !string.IsNullOrEmpty(p)).Distinct().ToList();
            var found = new Dictionary<string, (int Id, string First, string Last)>(StringComparer.Ordinal);
            for (int offset = 0; offset < pesels.Count; offset += PeselChunkSize)
            {
                var chunk = pesels.Skip(offset).Take(PeselChunkSize).ToList();
                var names = chunk.Select((_, i) => "@p" + i).ToList();
                await using var cmd = new SqlCommand($@"
                    SELECT pg.Id, o.Imie, o.Nazwisko, o.PESEL
                    FROM ModelDanychContainer.Osoby o
                    JOIN ModelDanychContainer.Pracownicy pr ON pr.Osoba_Id = o.Id
                    JOIN ModelDanychContainer.PracownicyGr pg ON pg.Pracownik_Id = pr.Id
                    WHERE o.PESEL IN ({string.Join(",", names)})
                    ORDER BY pg.Id", connection)
                { CommandTimeout = CommandTimeoutSeconds };
                for (int i = 0; i < chunk.Count; i++)
                {
                    cmd.Parameters.Add(names[i], System.Data.SqlDbType.NVarChar, 20).Value = chunk[i];
                }

                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    string pesel = reader.IsDBNull(3) ? null : reader.GetString(3).Trim();
                    if (string.IsNullOrEmpty(pesel) || found.ContainsKey(pesel)) continue;
                    found[pesel] = (reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
                }
            }

            ApplyMatches(leaves, found);
        }

        internal static void ApplyMatches(List<KadryEzlaLeave> leaves, IReadOnlyDictionary<string, (int Id, string First, string Last)> found)
        {
            foreach (var leave in leaves)
            {
                if (leave.Pesel != null && found.TryGetValue(leave.Pesel, out var match))
                {
                    leave.EmployeeId = match.Id;
                    leave.EmployeeFirstName = match.First;
                    leave.EmployeeLastName = match.Last;
                }
            }
        }
    }
}
