using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using InsERT.Moria.Place.Duze;
using InsERT.Moria.Sfera;

namespace NexoBridge.Services
{
    /// <summary>
    /// Nalicza listy płac i rachunki jednej firmy za miesiąc tym samym silnikiem, którego używa kreator "Naliczanie
    /// wynagrodzeń" w Gratyfikancie (IMenadzerNaliczaniaWynagrodzen, SposobNaliczenia = Automat). Mechanika sprawdzona
    /// w NexoBridgeKonsola (Program.ListyPlac.cs, --lp-podglad / --lp-nalicz) na bazie WARSZTATOWNIA.
    ///
    /// Listy NIE są zatwierdzane (robot nigdy sam nie zatwierdza; definicje u klientów mają ZatwierdzajListePoNaliczeniu = False).
    /// Ponowne uruchomienie za ten sam miesiąc: DaneKompletne = false i nic się nie zapisuje.
    /// Wymaga sesji ProductId.Gratyfikant. Inicjalizuj() bierze blokadę aplikacyjną nexo (gdy ktoś ma otwarty kreator -
    /// wyjątek blokady). Na końcu ZAWSZE Zakoncz() + Dispose(); Zakoncz() po cichu usuwa puste listy, dlatego brak
    /// pliku Schemas\Sledz.xsd jest sprawdzany PRZED startem (patrz KadryListyPlacLogic.EnsureSledzSchema).
    /// </summary>
    internal static class KadryListyPlacExtractor
    {
        public static KadryListyPlacOutcome Run(Uchwyt sfera, int year, int month, bool ignoreCalculationSchedule,
            KadryListyPlacCollector collector, List<string> warnings)
        {
            var outcome = new KadryListyPlacOutcome();
            IMenadzerNaliczaniaWynagrodzen manager = UchwytRozszerzenia.MenadzerNaliczaniaWynagrodzen(sfera);
            try
            {
                manager.Inicjalizuj();
                manager.SposobNaliczenia = SposobNaliczeniaWynagrodzenia.Automat;
                manager.Miesiac = new DateTime(year, month, 1);
                if (ignoreCalculationSchedule)
                {
                    // Dla ręcznego polecenia kadrowej symulujemy ostatni dzień miesiąca. Dzięki temu kreator uwzględnia umowy,
                    // których „przesunięcie naliczenia” przypada później niż dzisiejsza data. Automat zostawia bieżącą datę.
                    manager.DataOdniesienia = new DateTime(year, month, 1).AddMonths(1).AddDays(-1);
                }

                outcome.DataComplete = manager.DaneKompletne;
                CollectErrors(manager, warnings);

                if (outcome.DataComplete)
                {
                    manager.NaliczonoWynagrodzenieEventHandler += (sender, e) =>
                        collector.Add(e.Pracownik, e.Umowa, e.ListaWynagrodzen, e.Wynik.Value, e.Wynik.Description);

                    manager.NaliczWynagrodzenia();
                    outcome.Executed = true;
                    CollectErrors(manager, warnings);
                }
            }
            catch (Exception ex)
            {
                (outcome.ErrorCode, outcome.ErrorMessage) = KadryListyPlacLogic.ClassifyEngineException(ex);
                Console.Error.WriteLine($"[listy-plac-client-worker] Wyjątek silnika naliczania: {ex}");
            }
            finally
            {
                try
                {
                    manager.Zakoncz();
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[listy-plac-client-worker] Zakoncz() rzuciło: {ex.GetBaseException().Message}");
                    if (outcome.ErrorCode == null)
                    {
                        warnings.Add("Zakończenie pracy kreatora w Gratyfikancie zgłosiło błąd: " + ex.GetBaseException().Message);
                    }
                }

                try
                {
                    manager.Dispose();
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[listy-plac-client-worker] Dispose() rzuciło: {ex.GetBaseException().Message}");
                }
            }

            return outcome;
        }

        /// <summary>Teksty z ErrorInfo menedżera (ITypedDataErrorInfo): MemberErrors - klucz (IDataError) w ToString() daje treść,
        /// np. "Nie naliczono jeszcze wszystkich wynagrodzeń za poprzedni miesiąc." (pole Miesiac).</summary>
        private static void CollectErrors(IMenadzerNaliczaniaWynagrodzen manager, List<string> warnings)
        {
            try
            {
                var info = manager.ErrorInfo;
                if (info == null)
                {
                    return;
                }

                foreach (var group in info.MemberErrors)
                {
                    string text = group.Key?.ToString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        warnings.Add(text);
                    }
                }

                foreach (object error in (IEnumerable)info.Errors ?? Array.Empty<object>())
                {
                    string text = error?.ToString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        warnings.Add(text);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[listy-plac-client-worker] Nie udało się odczytać ErrorInfo: {ex.GetBaseException().Message}");
            }
        }
    }
}
