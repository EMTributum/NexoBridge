using InsERT.Moria.Kadry.Duze.Ked_zla.Schemas;
using NexoBridge.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace NexoBridge.Services
{
    /// <summary>Odpowiedź usługi ZUS platnikRaportyZla w postaci niezależnej od typów nexo (łatwa do podstawienia w testach).</summary>
    public class EzlaZusOdpowiedz
    {
        /// <summary>Kod ZUS: "0" = SUKCES, "101" = zły login/hasło/NIP, "100" = data starsza niż 30 dni. Null, gdy nie było odpowiedzi.</summary>
        public string Kod { get; set; }
        public string Opis { get; set; }
        public List<EzlaZusRaportPaczka> Raporty { get; set; } = new();
        /// <summary>Gdy wywołanie rzuciło wyjątek (sieć, SOAP) - tylko nazwa typu wyjątku, bez treści (mogłaby zawierać dane logowania).</summary>
        public string WyjatekTyp { get; set; }
    }

    public class EzlaZusRaportPaczka
    {
        public DateTime DataWygenerowania { get; set; }
        public byte[] Zawartosc { get; set; }
    }

    /// <summary>
    /// Czysta (bez SQL i bez sieci) logika pobierania e-ZLA: okno dat, mapowanie statusów ZUS, skrót loginu
    /// i zamiana sparsowanego raportu na model odpowiedzi. Kodów chorób (kodChorobyA..E) nie kopiuje nigdy.
    /// </summary>
    public static class KadryEzlaMapper
    {
        /// <summary>ZUS przyjmuje dataOd najwyżej 30 dni wstecz (kod 100 przy starszej) - używamy dziś-29 dla bezpieczeństwa.</summary>
        public const int MaxDaysBack = 29;
        public const int MaxDescriptionLength = 500;
        private const string DateFormat = "yyyy-MM-dd";
        private const string DateTimeFormat = "yyyy-MM-dd'T'HH:mm:ss";

        /// <summary>Data "od" wysyłana do ZUS: żądana albo dziś-29; nigdy wcześniejsza niż dziś-29 i nigdy późniejsza niż dziś.</summary>
        public static DateTime ResolveDateFrom(DateTime? requested, DateTime today)
        {
            DateTime earliest = today.Date.AddDays(-MaxDaysBack);
            if (requested == null) return earliest;
            DateTime value = requested.Value.Date;
            if (value < earliest) return earliest;
            return value > today.Date ? today.Date : value;
        }

        public static bool TryParseDate(string text, out DateTime date)
            => DateTime.TryParseExact(text?.Trim(), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

        /// <summary>Skrót SHA-256 loginu (bez rozróżniania wielkości liter), 16 znaków hex - do grupowania firm na jednym koncie biura.</summary>
        public static string HashLogin(string login)
        {
            if (string.IsNullOrWhiteSpace(login)) return null;
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(login.Trim().ToLowerInvariant()));
            return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        }

        /// <summary>Czy pominąć ZUS dla tego loginu: jego skrót jest na liście zakazanych w tym przebiegu.</summary>
        public static bool ShouldSkipLogin(string loginHash, IEnumerable<string> skipLoginHashes)
            => loginHash != null && skipLoginHashes != null && skipLoginHashes.Any(h => string.Equals(h?.Trim(), loginHash, StringComparison.OrdinalIgnoreCase));

        /// <summary>Status logowania wg odpowiedzi ZUS: kod "0" = OK, każdy inny kod = ZUS_ERROR, brak odpowiedzi/wyjątek = ERROR.</summary>
        public static string MapLoginStatus(EzlaZusOdpowiedz zus)
        {
            if (zus == null || zus.WyjatekTyp != null || string.IsNullOrWhiteSpace(zus.Kod)) return KadryEzlaLoginStatus.Error;
            return zus.Kod.Trim() == "0" ? KadryEzlaLoginStatus.Ok : KadryEzlaLoginStatus.ZusError;
        }

        /// <summary>Składa odpowiedź z wyniku ZUS. <paramref name="parse"/> otwiera jedną paczkę ZIP (może rzucić wyjątek -
        /// raport dostaje wtedy parsed=false i ostrzeżenie, reszta idzie dalej). Dopasowania do pracowników dodaje się osobno.</summary>
        public static KadryEzlaPobierzResponse BuildResponse(
            string databaseName, string nip, string loginHash, DateTime dateFrom, EzlaZusOdpowiedz zus, Func<byte[], raportEzla> parse)
        {
            var response = new KadryEzlaPobierzResponse
            {
                DatabaseName = databaseName,
                Nip = nip,
                LoginHash = loginHash,
                DateFrom = dateFrom.ToString(DateFormat, CultureInfo.InvariantCulture),
                LoginStatus = MapLoginStatus(zus),
                ZusCode = string.IsNullOrWhiteSpace(zus?.Kod) ? null : zus.Kod.Trim(),
                ZusDescription = Truncate(zus?.Opis),
            };

            if (response.LoginStatus == KadryEzlaLoginStatus.Error)
            {
                response.Message = zus?.WyjatekTyp != null
                    ? $"Błąd połączenia z usługą ZUS ({zus.WyjatekTyp})."
                    : "Usługa ZUS nie zwróciła odpowiedzi.";
                return response;
            }

            if (response.LoginStatus == KadryEzlaLoginStatus.ZusError)
            {
                return response;
            }

            foreach (var paczka in (zus.Raporty ?? new()).Where(r => r != null && r.Zawartosc != null))
            {
                string generatedAt = FormatDateTime(paczka.DataWygenerowania);
                var report = new KadryEzlaReport { GeneratedAt = generatedAt, SizeBytes = paczka.Zawartosc.Length };
                response.Reports.Add(report);
                try
                {
                    raportEzla raport = parse(paczka.Zawartosc);
                    if (raport == null) throw new InvalidOperationException("Pusty raport po odczycie paczki.");
                    report.Parsed = true;
                    AddRaport(response, report, raport, generatedAt);
                }
                catch (Exception ex)
                {
                    report.Parsed = false;
                    report.ParseError = $"Nie udało się odczytać paczki raportu ({ex.GetType().Name}).";
                    response.Warnings.Add($"Raport z {generatedAt}: {report.ParseError}");
                }
            }

            return response;
        }

        private static void AddRaport(KadryEzlaPobierzResponse response, KadryEzlaReport report, raportEzla raport, string generatedAt)
        {
            foreach (var d in raport.dokumentyEzla ?? new())
            {
                var dok = d?.daneDokumentu;
                var u = d?.daneUbezpieczonego;
                if (dok == null) continue;
                string hospitalFrom = NormalizeDateText(dok.okresWSzpitalu?.dataOd);
                string hospitalTo = NormalizeDateText(dok.okresWSzpitalu?.dataDo);
                // Celowo NIE kopiujemy kodChorobyA..E.
                response.Leaves.Add(new KadryEzlaLeave
                {
                    ReportGeneratedAt = generatedAt,
                    Series = Clean(dok.seria),
                    Number = Clean(dok.numer),
                    Status = Clean(dok.status),
                    Cancelled = IsTrue(dok.czyAnulowane),
                    IssueDate = FormatDate(dok.dataWystawienia),
                    DateFrom = FormatDate(dok.okresZwolnienia?.dataOd ?? default),
                    DateTo = FormatDate(dok.okresZwolnienia?.dataDo ?? default),
                    InHospital = hospitalFrom != null || hospitalTo != null,
                    HospitalFrom = hospitalFrom,
                    HospitalTo = hospitalTo,
                    MedicalIndications = Clean(dok.wskazaniaLekarskie),
                    RelationshipCode = Clean(dok.kodPokrewienstwa),
                    Pesel = IsPesel(u?.identyfikator) ? DigitsOnly(u.identyfikator.wartosc) : null,
                    FirstName = Clean(u?.imie),
                    LastName = Clean(u?.nazwisko),
                });
                report.LeavesCount++;
            }

            foreach (var k in raport.dokumentyEzlaK ?? new())
            {
                var dok = k?.daneDokumentu;
                if (dok == null) continue;
                response.Cancellations.Add(new KadryEzlaCancellation
                {
                    ReportGeneratedAt = generatedAt,
                    Series = Clean(dok.seria),
                    Number = Clean(dok.numer),
                    LeaveTo = FormatDate(dok.dataZwolnieniaDo),
                });
                report.CancellationsCount++;
            }
        }

        private static bool IsPesel(raportEzlaDokumentyEzlaDaneUbezpieczonegoIdentyfikator id)
            => id != null && !string.IsNullOrWhiteSpace(id.wartosc)
               && (string.IsNullOrWhiteSpace(id.typ) || id.typ.Trim().Equals("P", StringComparison.OrdinalIgnoreCase)
                   || id.typ.Trim().Equals("PESEL", StringComparison.OrdinalIgnoreCase));

        private static string DigitsOnly(string value) => new string((value ?? "").Where(char.IsDigit).ToArray());

        /// <summary>ZUS podaje flagi jako tekst: "T"/"TAK"/"1"/"true" = tak.</summary>
        public static bool IsTrue(string value)
        {
            string v = value?.Trim();
            if (string.IsNullOrEmpty(v)) return false;
            return v.Equals("T", StringComparison.OrdinalIgnoreCase) || v.Equals("TAK", StringComparison.OrdinalIgnoreCase)
                || v.Equals("1") || v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("Y", StringComparison.OrdinalIgnoreCase);
        }

        private static string Clean(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        private static string Truncate(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            string trimmed = value.Trim();
            return trimmed.Length <= MaxDescriptionLength ? trimmed : trimmed.Substring(0, MaxDescriptionLength);
        }

        private static string FormatDate(DateTime date)
            => date == default ? null : date.ToString(DateFormat, CultureInfo.InvariantCulture);

        private static string FormatDateTime(DateTime date)
            => date == default ? null : date.ToString(DateTimeFormat, CultureInfo.InvariantCulture);

        /// <summary>Okres w szpitalu przychodzi jako tekst - normalizujemy do RRRR-MM-DD, a niepoprawny/pusty tekst = null.</summary>
        private static string NormalizeDateText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            return DateTime.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed)
                ? parsed.ToString(DateFormat, CultureInfo.InvariantCulture)
                : null;
        }
    }
}
