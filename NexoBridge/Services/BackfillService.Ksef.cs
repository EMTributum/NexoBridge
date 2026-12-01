using InsERT.Moria.Sfera;
using InsERT.Mox.Product;
using Microsoft.Extensions.Logging;
using NexoBridge.Models;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NexoBridge.Services
{
    /// <summary>
    /// Uzupełnianie numerów KSeF na już zaksięgowanych zapisach (Rachmistrz: KPiR / VAT / EP, Rewizor: dekret DK + zapis VAT).
    /// Enumeracja (obecny NumerKsef zapisu) jest częścią zwykłej enumeracji backfillu - flaga IncludeKsef;
    /// tutaj tylko zapis: orkiestrator (WriteKsefAsync) rozdziela wiersze po bazach i dla każdej bazy odpala osobny proces
    /// potomny ("--backfill-write-ksef-worker", z tego samego powodu co zapis komentarzy), a WriteKsefForDatabase robi
    /// właściwą pracę wewnątrz tego procesu.
    ///
    /// Mechanika Sfery (sprawdzona w NexoBridgeKonsola, Program.KsefBackfill.cs): manager.Znajdz(encja) -> bo.Dane.NumerKSeF = numer ->
    /// bo.Zapisz(). Pusty numer to "" (null odrzuca walidacja - MemberIsNullError), więc "" i null znaczą "brak numeru".
    /// Błędy Sfery są dostępne tylko przez interfejs (Bledy implementowane jawnie). Nie ruszamy DokumentDoKsiegowania.NumerKSeF.
    /// W Rewizorze zapis numeru na dekrecie sam przenosi go na powiązany zapis VAT - dlatego dekrety idą przed VAT, a tuż
    /// przed każdym zapisem numer jest czytany ponownie (równy = "już był", inny = konflikt, nie nadpisujemy).
    /// </summary>
    public partial class BackfillService
    {
        private const int WriteKsefBaseTimeoutMinutes = 5;
        private const double WriteKsefSecondsPerRow = 2.0;

        // Prawdziwy numer KSeF: NIP sprzedawcy (10 cyfr) - data RRRRMMDD - 12 znaków hex - 2 znaki hex (wielkie litery).
        // Klasyfikator wysyła tylko takie numery; tu druga linia obrony przed wpisaniem śmieci na zapis księgowy.
        private static readonly System.Text.RegularExpressions.Regex KsefNumberFormat = new(
            @"^\d{10}-\d{8}-[0-9A-F]{12}-[0-9A-F]{2}$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        public static bool CzyNumerKsef(string numer)
        {
            return !string.IsNullOrWhiteSpace(numer) && KsefNumberFormat.IsMatch(numer.Trim());
        }

        private static TimeSpan WriteKsefTimeout(int rowCount)
        {
            double minutes = WriteKsefBaseTimeoutMinutes + Math.Max(0, rowCount) * WriteKsefSecondsPerRow / 60.0;
            return TimeSpan.FromMinutes(Math.Min(WriteCommentsMaxTimeoutMinutes, minutes));
        }

        public sealed class WriteKsefResult
        {
            public int Written { get; set; }
            public int AlreadyPresent { get; set; }
            public int Conflicts { get; set; }
            public int Failed { get; set; }
            public int Verified { get; set; }
            public int Unverified { get; set; }
            public List<BackfillKsefProblem> Problems { get; set; } = new List<BackfillKsefProblem>();
        }

        // ================== ORKIESTRACJA ==================

        public async Task<BackfillWriteKsefReport> WriteKsefAsync(BackfillWriteKsefJob job, Action<int, string> raportujPostep, CancellationToken cancellationToken)
        {
            var report = new BackfillWriteKsefReport { JobId = job.JobId };
            var groups = job.Rows
                .Where(r => !string.IsNullOrWhiteSpace(r.KsefNumber))
                .GroupBy(r => r.DatabaseName)
                .ToList();
            int total = Math.Max(1, groups.Count);

            for (int i = 0; i < groups.Count; i++)
            {
                string dbName = groups[i].Key;
                List<BackfillKsefRow> rows = groups[i].ToList();
                raportujPostep?.Invoke((int)(i * 100m / total), $"Baza {i + 1}/{total}: {dbName}");

                ProductId produkt = ResolveProduct(rows.Select(r => r.Product).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)));
                (WriteKsefResult result, string error) = await WriteKsefInChildProcessAsync(
                    job.Username, job.Password, dbName, produkt, rows, cancellationToken);

                if (error != null)
                {
                    _logger.LogError("[BACKFILL KSEF BŁĄD] Baza {Database}: {Message}", dbName, error);
                    foreach (var row in rows)
                    {
                        report.Problems.Add(new BackfillKsefProblem
                        {
                            DatabaseName = dbName,
                            EntityType = row.EntityType,
                            RachmistrzId = row.RachmistrzId,
                            NumerDokumentu = row.NumerDokumentu,
                            Status = "failed",
                            Message = error
                        });
                    }
                    report.Failed += rows.Count;
                    continue;
                }

                report.Written += result.Written;
                report.AlreadyPresent += result.AlreadyPresent;
                report.Conflicts += result.Conflicts;
                report.Failed += result.Failed;
                report.Verified += result.Verified;
                report.Unverified += result.Unverified;
                report.Problems.AddRange(result.Problems);
            }

            string podsumowanie = $"Dopisane={report.Written}, już były={report.AlreadyPresent}, konflikty={report.Conflicts}, błędy={report.Failed}, zweryfikowane={report.Verified}, niezweryfikowane={report.Unverified}.";
            raportujPostep?.Invoke(100, "Zakończono. " + podsumowanie);
            bool cokolwiekOk = report.Written + report.AlreadyPresent > 0;
            report.Status = report.Failed > 0 && !cokolwiekOk ? "FAILED"
                : report.Failed > 0 || report.Unverified > 0 || report.Conflicts > 0 ? "PARTIAL_SUCCESS" : "SUCCESS";
            report.Message = podsumowanie;
            return report;
        }

        // ================== PRACA W PROCESIE POTOMNYM ==================

        /// <summary>Wpisuje numery KSeF dla wierszy jednej bazy. Kolejność: dekrety (DK) przed resztą, żeby numer z dekretu
        /// przeniesiony na zapis VAT był przy jego wierszu rozpoznany jako "już był". <paramref name="onRow"/> dostaje wynik
        /// każdego wiersza zaraz po jego przetworzeniu.</summary>
        public WriteKsefResult WriteKsefForDatabase(Uchwyt sfera, List<BackfillKsefRow> rows, Action<BackfillWriteKsefRowResult> onRow = null)
        {
            var result = new WriteKsefResult();
            string dbLabel = rows.FirstOrDefault()?.DatabaseName ?? "?";

            IEnumerable<int> kolejnosc = Enumerable.Range(0, rows.Count)
                .OrderBy(i => string.Equals(rows[i].EntityType, "DK", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(i => i);

            foreach (int i in kolejnosc)
            {
                BackfillKsefRow row = rows[i];
                var wynik = new BackfillWriteKsefRowResult { Index = i, Status = "failed" };

                try
                {
                    ZapiszNumerKsef(sfera, row, wynik);
                }
                catch (Exception ex)
                {
                    wynik.Status = "failed";
                    wynik.Error = $"wyjątek: {ex.GetBaseException().Message}";
                }

                ZliczWynikKsef(result, row, wynik);
                onRow?.Invoke(wynik);
            }

            _logger.LogInformation("[BACKFILL KSEF] {Database}: wierszy={Rows}; dopisane={Written}; już były={Already}; konflikty={Conflicts}; błędy={Failed}; zweryfikowane={Verified}; niezweryfikowane={Unverified}",
                dbLabel, rows.Count, result.Written, result.AlreadyPresent, result.Conflicts, result.Failed, result.Verified, result.Unverified);
            return result;
        }

        private static void ZliczWynikKsef(WriteKsefResult result, BackfillKsefRow row, BackfillWriteKsefRowResult wynik)
        {
            BackfillKsefProblem Problem(string status, string komunikat) => new BackfillKsefProblem
            {
                DatabaseName = row.DatabaseName,
                EntityType = row.EntityType,
                RachmistrzId = row.RachmistrzId,
                NumerDokumentu = row.NumerDokumentu,
                Status = status,
                Message = komunikat,
                CurrentKsef = wynik.CurrentKsef
            };

            switch (wynik.Status)
            {
                case "written":
                    result.Written++;
                    if (wynik.Verified)
                    {
                        result.Verified++;
                    }
                    else
                    {
                        result.Unverified++;
                        result.Problems.Add(Problem("unverified", wynik.Error ?? "zapis przyjęty, ale odczyt kontrolny nie potwierdził numeru"));
                    }
                    break;
                case "alreadyPresent":
                    result.AlreadyPresent++;
                    break;
                case "conflict":
                    result.Conflicts++;
                    result.Problems.Add(Problem("conflict", $"w Nexo jest już inny numer KSeF ({wynik.CurrentKsef}) - nie nadpisano"));
                    break;
                default:
                    result.Failed++;
                    result.Problems.Add(Problem("failed", wynik.Error ?? "nieznany błąd"));
                    break;
            }
        }

        // Jeden wiersz: odczyt aktualnego numeru (nowe zapytanie) -> zapis -> odczyt kontrolny (nowe zapytanie).
        private void ZapiszNumerKsef(Uchwyt sfera, BackfillKsefRow row, BackfillWriteKsefRowResult wynik)
        {
            string numer = row.KsefNumber?.Trim();
            if (string.IsNullOrWhiteSpace(numer))
            {
                wynik.Error = "brak numeru KSeF do wpisania.";
                return;
            }

            if (!CzyNumerKsef(numer))
            {
                wynik.Error = $"numer '{numer}' nie ma formatu KSeF (NIP-RRRRMMDD-12 znaków hex-2 znaki hex) - nie wpisano.";
                return;
            }

            if (!InterfaceByEntityType.TryGetValue(row.EntityType ?? string.Empty, out string interfejs))
            {
                wynik.Error = "nieznany typ encji.";
                return;
            }

            object manager = SferaReflectionHelpers.GetManagerByInterfaceName(sfera, interfejs);
            if (manager == null)
            {
                wynik.Error = $"brak menedżera {interfejs} w tej bazie.";
                return;
            }

            object encja = SferaZapisyQueries.ZapisPoId(manager, row.EntityType, row.RachmistrzId);
            if (encja == null)
            {
                wynik.Error = $"nie znaleziono zapisu {row.EntityType} Id={row.RachmistrzId}.";
                return;
            }

            // Tuż przed zapisem: w Rewizorze dekret mógł już przenieść numer na ten zapis VAT; ktoś mógł też wpisać numer ręcznie.
            string obecny = CzytajNumerKsef(encja);
            if (obecny != null)
            {
                wynik.CurrentKsef = obecny;
                wynik.Status = string.Equals(obecny, numer, StringComparison.OrdinalIgnoreCase) ? "alreadyPresent" : "conflict";
                return;
            }

            object bo = null;
            try
            {
                bo = ((dynamic)manager).Znajdz((dynamic)encja);
                if (bo == null)
                {
                    wynik.Error = "Znajdz(encja) nie zwróciło obiektu biznesowego.";
                    return;
                }

                object dane = SferaReflectionHelpers.TryReadPropertyPath(bo, "Dane", out object d) && d != null ? d : WlasciwoscZInterfejsu(bo, "Dane");
                PropertyInfo wlasciwosc = dane?.GetType().GetProperty("NumerKSeF");
                if (wlasciwosc == null || !wlasciwosc.CanWrite)
                {
                    wynik.Error = "zapis nie ma zapisywalnej właściwości NumerKSeF.";
                    return;
                }

                wlasciwosc.SetValue(dane, numer);
                bool zapisano = (bool)((dynamic)bo).Zapisz();
                if (!zapisano)
                {
                    string bledy = KadryDeklaracjeLogic.FormatErrors(WlasciwoscZInterfejsu(bo, "Bledy") as IEnumerable);
                    wynik.Error = "Nexo odrzuciło zapis: " + (string.IsNullOrWhiteSpace(bledy) ? "Zapisz() = false (bez opisu błędu)" : bledy);
                    return;
                }
            }
            catch (Exception ex)
            {
                string bledy = bo != null ? KadryDeklaracjeLogic.FormatErrors(WlasciwoscZInterfejsu(bo, "Bledy") as IEnumerable) : null;
                wynik.Error = $"{ex.GetBaseException().Message}" + (string.IsNullOrWhiteSpace(bledy) ? string.Empty : $"; {bledy}");
                return;
            }
            finally
            {
                try { (bo as IDisposable)?.Dispose(); } catch { /* sprzątanie - wyniku nie psujemy */ }
            }

            wynik.Status = "written";
            try
            {
                object menedzerKontrolny = SferaReflectionHelpers.GetManagerByInterfaceName(sfera, interfejs);
                object poZapisie = SferaZapisyQueries.ZapisPoId(menedzerKontrolny, row.EntityType, row.RachmistrzId);
                string poOdczycie = CzytajNumerKsef(poZapisie);
                wynik.Verified = string.Equals(poOdczycie, numer, StringComparison.OrdinalIgnoreCase);
                if (!wynik.Verified)
                {
                    wynik.CurrentKsef = poOdczycie;
                    wynik.Error = $"odczyt kontrolny pokazuje numer: {poOdczycie ?? "(pusty)"}";
                }
            }
            catch (Exception ex)
            {
                wynik.Verified = false;
                wynik.Error = $"odczyt kontrolny nieudany: {ex.GetBaseException().Message}";
            }
        }

        // Bledy (i bywa Dane) są implementowane jawnie - widać je tylko przez interfejs, nie przez dynamic.
        private static object WlasciwoscZInterfejsu(object obiekt, string nazwa)
        {
            if (obiekt == null)
            {
                return null;
            }

            foreach (Type typ in new[] { obiekt.GetType() }.Concat(obiekt.GetType().GetInterfaces()))
            {
                PropertyInfo p = typ.GetProperty(nazwa);
                if (p != null && p.GetIndexParameters().Length == 0)
                {
                    try
                    {
                        return p.GetValue(obiekt);
                    }
                    catch
                    {
                        // próbujemy kolejny interfejs
                    }
                }
            }

            return null;
        }

        // ================== SPAWNOWANIE PROCESU POTOMNEGO ==================

        private async Task<(WriteKsefResult Result, string Error)> WriteKsefInChildProcessAsync(
            string username, string password, string databaseName, ProductId produkt, List<BackfillKsefRow> rows, CancellationToken cancellationToken)
        {
            var request = new BackfillWriteKsefClientWorkerRequest
            {
                Username = username,
                Password = password,
                DatabaseName = databaseName,
                Product = produkt.ToString(),
                Rows = rows
            };

            (string stdout, string stderr, int exitCode, string spawnError) = await RunChildWorkerAsync(
                "--backfill-write-ksef-worker", request, WriteKsefTimeout(rows.Count), cancellationToken);

            string resultJson = ExtractBetweenMarkers(stdout, global::NexoBridge.Program.BackfillWorkerResultStartMarker, global::NexoBridge.Program.BackfillWorkerResultEndMarker);
            if (resultJson == null)
            {
                string przyczyna = spawnError
                    ?? (!string.IsNullOrWhiteSpace(stderr) ? Truncate(stderr.Trim(), 500) : $"kod wyjścia {exitCode}, brak wyniku");
                WriteKsefResult czesciowy = OdtworzKsefZWynikowWierszy(stdout, rows, przyczyna);
                if (czesciowy != null)
                {
                    _logger.LogWarning("Proces zapisujący numery KSeF dla bazy {Database} przerwany ({Przyczyna}) - odtworzono wyniki wierszy.", databaseName, przyczyna);
                    return (czesciowy, null);
                }

                if (spawnError != null)
                {
                    return (null, spawnError);
                }

                _logger.LogWarning("Proces zapisujący numery KSeF dla bazy {Database}: brak wyniku (kod {ExitCode}). stdout={Stdout} stderr={Stderr}",
                    databaseName, exitCode, Truncate(stdout, 2000), Truncate(stderr, 2000));
                return (null, !string.IsNullOrWhiteSpace(stderr)
                    ? stderr.Trim()
                    : $"Proces potomny zakończył się kodem {exitCode} bez rozpoznawalnego wyniku.");
            }

            BackfillWriteKsefClientWorkerResponse response;
            try
            {
                response = JsonSerializer.Deserialize<BackfillWriteKsefClientWorkerResponse>(resultJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Proces zapisujący numery KSeF dla bazy {Database}: niepoprawny JSON wyniku: {ResultJson}", databaseName, Truncate(resultJson, 2000));
                return (null, $"Nie udało się rozebrać wyniku procesu potomnego: {ex.Message}");
            }

            if (!string.IsNullOrWhiteSpace(stderr))
            {
                _logger.LogWarning("Proces zapisujący numery KSeF dla bazy {Database} zgłosił ostrzeżenia: {Stderr}", databaseName, stderr.Trim());
            }

            if (!string.Equals(response.Status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
            {
                return (null, response.Error ?? "Nieznany błąd procesu potomnego.");
            }

            return (new WriteKsefResult
            {
                Written = response.Written,
                AlreadyPresent = response.AlreadyPresent,
                Conflicts = response.Conflicts,
                Failed = response.Failed,
                Verified = response.Verified,
                Unverified = response.Unverified,
                Problems = response.Problems ?? new List<BackfillKsefProblem>()
            }, null);
        }

        // Wyniki wierszy z linii BackfillWorkerRowMarker po zabiciu procesu. Wiersze bez wyniku = nieprzetworzone (błąd;
        // ponowne uruchomienie je dopisze, bo Klasyfikator zobaczy je jako puste), a zapisane przed przerwaniem nie
        // przeszły odczytu kontrolnego, jeśli wynik wiersza go nie zawierał.
        private static WriteKsefResult OdtworzKsefZWynikowWierszy(string stdout, List<BackfillKsefRow> rows, string przyczyna)
        {
            var wyniki = new Dictionary<int, BackfillWriteKsefRowResult>();
            foreach (string linia in (stdout ?? string.Empty).Split('\n'))
            {
                string tresc = linia.Trim();
                if (!tresc.StartsWith(global::NexoBridge.Program.BackfillWorkerRowMarker, StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    var wynik = JsonSerializer.Deserialize<BackfillWriteKsefRowResult>(
                        tresc.Substring(global::NexoBridge.Program.BackfillWorkerRowMarker.Length),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (wynik != null && wynik.Index >= 0 && wynik.Index < rows.Count)
                    {
                        wyniki[wynik.Index] = wynik;
                    }
                }
                catch (JsonException)
                {
                    // Ucięta ostatnia linia przy zabiciu procesu - pomijamy.
                }
            }

            if (wyniki.Count == 0)
            {
                return null;
            }

            var result = new WriteKsefResult();
            for (int i = 0; i < rows.Count; i++)
            {
                BackfillKsefRow row = rows[i];
                if (!wyniki.TryGetValue(i, out BackfillWriteKsefRowResult wynik))
                {
                    wynik = new BackfillWriteKsefRowResult
                    {
                        Index = i,
                        Status = "failed",
                        Error = $"proces przerwany ({przyczyna}) - wiersz nieprzetworzony, ponowne uruchomienie go dopisze"
                    };
                }

                ZliczWynikKsef(result, row, wynik);
            }

            return result;
        }
    }
}
