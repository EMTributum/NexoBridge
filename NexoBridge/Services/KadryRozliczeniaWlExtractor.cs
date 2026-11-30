using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using InsERT.Moria.Klienci;
using InsERT.Moria.ModelDanych;
using InsERT.Moria.Sfera;
using NexoBridge.Models;

namespace NexoBridge.Services
{
    /// <summary>
    /// Nalicza zbiorczo składki ZUS właścicieli i osób współpracujących jednej firmy za miesiąc - odtwarza regułę automatyzacji nexo
    /// "Nalicz składki ZUS zbiorczo" (NaliczSkladkiZUSZbiorczoHarmonogramCzynnoscAutomatyzacji). Mechanika sprawdzona w NexoBridgeKonsola
    /// (Program.RozliczeniaWlascicielskie.cs, --rw-podglad / --rw-nalicz) na bazie WARSZTATOWNIA:
    ///   - dla każdej osoby najnowszy wpis UbezpieczenieWlascicielskieZus ważny w miesiącu,
    ///   - pominięcie osoby, która ma już naliczenie ZUS właściciela / osoby współpracującej za ten miesiąc,
    ///   - IUbezpieczeniaWlascicielskieZus.NaliczSkladkiZUS(wpis, koniec miesiąca, dzisiaj, przelicz: true) -> ObliczPolaWyliczane -> Zapisz.
    /// Statusu księgowego naliczeń robot nie zmienia. Wymaga sesji ProductId.Rachmistrz.
    /// </summary>
    internal static class KadryRozliczeniaWlExtractor
    {
        public static KadryRozliczeniaWlOutcome Run(Uchwyt sfera, int year, int month, DateTime today, List<string> warnings)
        {
            var outcome = new KadryRozliczeniaWlOutcome();
            DateTime monthStart = new DateTime(year, month, 1);
            DateTime monthEnd = monthStart.AddMonths(1).AddDays(-1);

            try
            {
                IUbezpieczeniaWlascicielskieZus ubezpieczenia = UchwytRozszerzenia.UbezpieczeniaWlascicielskieZus(sfera);
                INaliczeniaSkladekZus naliczenia = UchwytRozszerzenia.NaliczeniaSkladekZus(sfera);

                // Naliczenia ZUS właściciela / osoby współpracującej za miesiąc (jak ZusOwnerContributionExtractor).
                // NaliczenieSkladekZus.Wspolnik to PodmiotHistoria - porównujemy podmiot, dla którego jest ta historia.
                DateTime monthAfter = monthStart.AddMonths(1);
                HashSet<int> existingSubjects = ((IEnumerable)((dynamic)naliczenia.Dane).Wszystkie())
                    .Cast<NaliczenieSkladekZus>()
                    .Where(n => n.MiesiacNaliczenia >= monthStart && n.MiesiacNaliczenia < monthAfter)
                    .Where(n => n.Rodzaj == null || n.Rodzaj.NaliczenieSkladekZUSWlasciciela || n.Rodzaj.NaliczenieSkladekZUSOsobyWspolpracujacej)
                    .Select(n => n.Wspolnik?.PodmiotDlaKtoregoHistoria?.Id)
                    .Where(id => id.HasValue)
                    .Select(id => id.Value)
                    .ToHashSet();

                List<KadryRozliczeniaWlInsurance> all = ((IEnumerable)((dynamic)ubezpieczenia.Dane).Wszystkie())
                    .Cast<UbezpieczenieWlascicielskieZus>()
                    .Where(u => u.Osoba != null)
                    .Select(ToInsurance)
                    .ToList();

                List<KadryRozliczeniaWlInsurance> toConsider = KadryRozliczeniaWlLogic.SelectLatestPerPerson(all, monthEnd);
                if (toConsider.Count == 0)
                {
                    outcome.NoInsurances = true;
                    return outcome;
                }

                foreach (KadryRozliczeniaWlInsurance insurance in toConsider)
                {
                    outcome.People.Add(ProcessPerson(ubezpieczenia, insurance, existingSubjects, year, monthEnd, today, warnings));
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[rozliczenia-wl-client-worker] Wyjątek przy naliczaniu: {ex}");
                if (outcome.People.Count == 0)
                {
                    outcome.ErrorCode = KadryRozliczeniaWlErrorCode.EngineError;
                    outcome.ErrorMessage = $"Błąd odczytu ubezpieczeń lub naliczeń w Nexo (nic nie zostało naliczone): {KadryRozliczeniaWlLogic.Truncate(ex.GetBaseException().Message, KadryRozliczeniaWlLogic.MaxMessageLength)}";
                }
                else
                {
                    warnings.Add($"Naliczanie przerwane błędem w Nexo: {KadryRozliczeniaWlLogic.Truncate(ex.GetBaseException().Message, KadryRozliczeniaWlLogic.MaxMessageLength)}");
                }
            }

            return outcome;
        }

        private static KadryRozliczeniaWlPerson ProcessPerson(IUbezpieczeniaWlascicielskieZus ubezpieczenia, KadryRozliczeniaWlInsurance insurance,
            HashSet<int> existingSubjects, int year, DateTime monthEnd, DateTime today, List<string> warnings)
        {
            string name = insurance.PersonName;
            if (!insurance.SubjectId.HasValue)
            {
                // Bez podmiotu nie da się sprawdzić, czy naliczenie już jest - wolimy nie naliczać, niż zdublować.
                return KadryRozliczeniaWlLogic.FailedPerson(name, KadryRozliczeniaWlLogic.SubjectUnknownMessage);
            }

            if (KadryRozliczeniaWlLogic.IsAlreadyCalculated(insurance, existingSubjects))
            {
                return KadryRozliczeniaWlLogic.SkippedPerson(name);
            }

            try
            {
                using (IUbezpieczenieWlascicielskieZus ubezpieczenieBo = ubezpieczenia.Znajdz(x => x.Id == insurance.Id))
                using (INaliczenieSkladekZus naliczenie = ubezpieczenia.NaliczSkladkiZUS(ubezpieczenieBo, monthEnd, today, true))
                {
                    if (naliczenie == null)
                    {
                        return KadryRozliczeniaWlLogic.FailedPerson(name, KadryRozliczeniaWlLogic.NotCalculatedMessage);
                    }

                    naliczenie.ObliczPolaWyliczane();

                    var components = new List<KadryRozliczeniaWlComponent>();
                    foreach (var skladnik in naliczenie.Dane.Skladniki)
                    {
                        components.Add(new KadryRozliczeniaWlComponent { Name = skladnik.Rodzaj?.Nazwa, Amount = skladnik.Kwota });
                    }

                    KadryRozliczeniaWlPerson person = KadryRozliczeniaWlLogic.CreatedPerson(
                        name, components, naliczenie.UbezpieczenieSpoleczne, naliczenie.UbezpieczenieZdrowotne, naliczenie.DoZaplaty);

                    if (!naliczenie.Zapisz())
                    {
                        string errors = KadryRozliczeniaWlLogic.FormatErrors(naliczenie.Bledy);
                        return KadryRozliczeniaWlLogic.FailedPerson(name, string.IsNullOrWhiteSpace(errors) ? "Nexo nie zapisało naliczenia (bez opisu błędu)." : errors);
                    }

                    existingSubjects.Add(insurance.SubjectId.Value);

                    string warning = KadryRozliczeniaWlLogic.ZeroSocialWarning(person, insurance, year, monthEnd);
                    if (warning != null)
                    {
                        warnings.Add(warning);
                    }

                    string mismatch = KadryRozliczeniaWlLogic.BreakdownMismatchWarning(person);
                    if (mismatch != null)
                    {
                        warnings.Add(mismatch);
                    }

                    return person;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[rozliczenia-wl-client-worker] Wyjątek przy naliczaniu osoby (wpis #{insurance.Id}): {ex}");
                return KadryRozliczeniaWlLogic.FailedPerson(name, ex.GetBaseException().Message);
            }
        }

        private static KadryRozliczeniaWlInsurance ToInsurance(UbezpieczenieWlascicielskieZus u)
        {
            var insurance = new KadryRozliczeniaWlInsurance
            {
                Id = u.Id,
                PersonId = u.Osoba.Id,
                ValidFrom = u.WazneOd,
                Vacation = u.WakacjeSkladkowe,
                Suspended = u.ZawieszenieDzialalnosci,
                PersonName = PersonName(u),
                SubjectId = SubjectId(u),
            };

            foreach (var ps in u.PodstawySkladek)
            {
                insurance.Bases.Add(new KadryRozliczeniaWlBase { Type = ps.Typ, ValidFrom = ps.WaznaOd, Value = ps.Wartosc });
            }

            return insurance;
        }

        private static string PersonName(UbezpieczenieWlascicielskieZus u)
        {
            try { return $"{u.Osoba.Imie} {u.Osoba.Nazwisko}".Trim(); } catch { return $"osoba #{u.Osoba?.Id}"; }
        }

        private static int? SubjectId(UbezpieczenieWlascicielskieZus u)
        {
            try { return ((dynamic)u.Osoba).Podmiot.Id; } catch { return null; }
        }
    }
}
