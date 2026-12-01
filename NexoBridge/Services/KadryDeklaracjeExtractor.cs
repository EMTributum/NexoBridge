using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using InsERT.Moria.DeklaracjeZUS;
using InsERT.Moria.ModelDanych;
using InsERT.Moria.Sfera;
using NexoBridge.Models;
using static NexoBridge.Services.SferaReflectionHelpers;

namespace NexoBridge.Services
{
    /// <summary>
    /// Tworzy w Nexo (sesja Gratyfikanta) deklarację rozliczeniową ZUS i "Zaliczkę miesięczną od wypłat" za miesiąc. Mechanika sprawdzona
    /// w NexoBridgeKonsola (Program.DeklaracjeKadrowe.cs, --dk-podglad / --dk-nalicz) na bazie WARSZTATOWNIA:
    ///   - ZUS: IDeklaracjeZUS.UtworzDeklaracjeRozliczeniowe(miesiąc) (jedna deklaracja na płatnika: DRA + RCA/RZA + RSA) -> Przelicz -> Zapisz;
    ///     gdy deklaracja rozliczeniowa (RodzajDeklaracji = 1) za miesiąc już istnieje - nie ruszamy jej, tylko pokazujemy.
    ///   - zaliczka: tylko gdy za miesiąc są wypłaty lub rachunki; IDeklaracje.Utworz() + Wylicz(Moja firma, wzorzec, od, do, null) -> Zapisz;
    ///     gdy zaliczka za miesiąc już istnieje - nie ruszamy jej.
    /// Niczego nie eksportujemy do Płatnika i niczego nie wysyłamy. Zatwierdzenie list sprawdza wołający (przed tą klasą).
    /// </summary>
    internal static class KadryDeklaracjeExtractor
    {
        public static KadryDeklaracjeOutcome Run(Uchwyt sfera, int year, int month, KadryDeklaracjeListStats stats, List<string> warnings)
        {
            var outcome = new KadryDeklaracjeOutcome
            {
                ListsCount = stats.ListsCount,
                UnapprovedListsCount = stats.UnapprovedCount,
            };

            DateTime monthStart = new DateTime(year, month, 1);
            DateTime monthEnd = monthStart.AddMonths(1).AddDays(-1);

            try
            {
                RunZus(sfera, monthStart, outcome, warnings);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[deklaracje-client-worker] Wyjątek przy deklaracji ZUS: {ex}");
                outcome.ZusError = $"Błąd przy tworzeniu deklaracji ZUS w Nexo: {KadryDeklaracjeLogic.Truncate(ex.GetBaseException().Message, KadryDeklaracjeLogic.MaxMessageLength)}";
            }

            if (stats.PaymentsCount <= 0)
            {
                outcome.Advance = KadryDeklaracjeLogic.NoPayoutsAdvance();
                return outcome;
            }

            try
            {
                outcome.Advance = RunAdvance(sfera, monthStart, monthEnd, stats.WithheldTax);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[deklaracje-client-worker] Wyjątek przy zaliczce: {ex}");
                outcome.Advance = KadryDeklaracjeLogic.FailedAdvance($"Błąd przy tworzeniu zaliczki w Nexo: {ex.GetBaseException().Message}");
            }

            return outcome;
        }

        // ---------------------------------------------------------------------------------------------
        // Deklaracja rozliczeniowa ZUS
        // ---------------------------------------------------------------------------------------------

        private static void RunZus(Uchwyt sfera, DateTime monthStart, KadryDeklaracjeOutcome outcome, List<string> warnings)
        {
            IDeklaracjeZUS deklaracje = UchwytRozszerzenia.DeklaracjeZUS(sfera);
            DateTime monthAfter = monthStart.AddMonths(1);

            List<DeklaracjaZUS> existing = ((IEnumerable)deklaracje.Dane.Wszystkie(Array.Empty<string>())).Cast<DeklaracjaZUS>()
                .Where(d => d.Miesiac >= monthStart && d.Miesiac < monthAfter)
                .Where(d => KadryDeklaracjeLogic.IsSettlementKind(d.RodzajDeklaracji))
                .ToList();

            if (existing.Count > 0)
            {
                foreach (DeklaracjaZUS d in existing)
                {
                    outcome.Declarations.Add(Describe(d, KadryDeklaracjeItemStatus.Skipped, null));
                }

                return;
            }

            List<IDeklaracjaZUS> created = deklaracje.UtworzDeklaracjeRozliczeniowe(monthStart)?.ToList() ?? new List<IDeklaracjaZUS>();
            if (created.Count == 0)
            {
                outcome.ZusNothingToCreate = true;
                return;
            }

            foreach (IDeklaracjaZUS bo in created)
            {
                string payer = null;
                try
                {
                    DeklaracjaZUS dane = bo.Dane;
                    payer = dane.Platnik?.NazwaSkrocona;

                    try
                    {
                        bo.Przelicz();
                    }
                    catch (Exception ex)
                    {
                        // Decyzja szefa: gdy przeliczenie rzuci wyjątek, deklaracji NIE zapisujemy (mogłaby mieć złe kwoty).
                        Console.Error.WriteLine($"[deklaracje-client-worker] Wyjątek przy przeliczeniu deklaracji ZUS: {ex}");
                        outcome.Declarations.Add(KadryDeklaracjeLogic.RecalcFailedItem(payer, ex.GetBaseException().Message));
                        continue;
                    }

                    if (bo.Zapisz())
                    {
                        outcome.Declarations.Add(Describe(dane, KadryDeklaracjeItemStatus.Created, null));
                    }
                    else
                    {
                        string errors = KadryDeklaracjeLogic.FormatErrors(bo.Bledy);
                        outcome.Declarations.Add(Describe(dane, KadryDeklaracjeItemStatus.Failed,
                            string.IsNullOrWhiteSpace(errors) ? "Nexo nie zapisało deklaracji (bez opisu błędu)." : errors));
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[deklaracje-client-worker] Wyjątek przy zapisie deklaracji ZUS: {ex}");
                    outcome.Declarations.Add(KadryDeklaracjeLogic.ZusItem(KadryDeklaracjeItemStatus.Failed, payer, 0m, 0m, 0m, 0, 0, ex.GetBaseException().Message));
                }
                finally
                {
                    try { bo.Dispose(); } catch { /* sprzątanie - wyniku nie psujemy */ }
                }
            }
        }

        /// <summary>Płatnik, kwoty DRA (społeczne, zdrowotne, FP + FGŚP) i liczba RCA/RZA oraz RSA.</summary>
        private static KadryDeklaracjeZus Describe(DeklaracjaZUS d, string status, string error)
        {
            decimal social = 0m, health = 0m, laborFunds = 0m;
            foreach (object dra in d.DeklaracjeDRA ?? (IEnumerable)Array.Empty<object>())
            {
                social += ReadDecimalCandidate(dra, "KwotaSpoleczne") ?? 0m;
                health += ReadDecimalCandidate(dra, "KwotaZdrowotne") ?? 0m;
                laborFunds += ReadDecimalCandidate(dra, "KwotaFPiFGSP") ?? 0m;
            }

            return KadryDeklaracjeLogic.ZusItem(status, d.Platnik?.NazwaSkrocona, social, health, laborFunds,
                d.DeklaracjeRCAiRZA?.Count ?? 0, d.DeklaracjeRSA?.Count ?? 0, error);
        }

        // ---------------------------------------------------------------------------------------------
        // Zaliczka miesięczna od wypłat
        // ---------------------------------------------------------------------------------------------

        private static KadryDeklaracjeAdvance RunAdvance(Uchwyt sfera, DateTime monthStart, DateTime monthEnd, decimal withheld)
        {
            object mgrDeklaracji = GetManagerByInterfaceName(sfera, "IDeklaracje");
            if (mgrDeklaracji == null)
            {
                return KadryDeklaracjeLogic.FailedAdvance("Sfera nie udostępniła menedżera deklaracji (IDeklaracje).");
            }

            // 1) Zaliczka za miesiąc już istnieje - pokazujemy, nie tworzymy drugiej.
            TryReadPropertyPath(mgrDeklaracji, "Dane", out object daneDeklaracji);
            List<object> all = ((IEnumerable)((dynamic)daneDeklaracji).Wszystkie()).Cast<object>().Where(d => d != null).ToList();
            object existing = all.FirstOrDefault(d => KadryDeklaracjeLogic.IsAdvanceForMonth(
                ReadStringCandidate(d, "Nazwa"), ReadDateCandidate(d, "Okres.DataPoczatkowa"), monthStart));
            if (existing != null)
            {
                return KadryDeklaracjeLogic.PresentAdvance(KadryDeklaracjeItemStatus.Skipped,
                    ReadStringCandidate(existing, "Nazwa"), ReadDecimalCandidate(existing, "KwotaZobowiazania") ?? 0m, withheld);
            }

            // 2) Wzorzec zaliczki obowiązujący na koniec miesiąca (Znajdz(typ, data), w razie braku najwyższe "(N)").
            object mgrWersji = GetManagerByInterfaceName(sfera, "IWersjeDeklaracji");
            if (mgrWersji == null)
            {
                return KadryDeklaracjeLogic.FailedAdvance("Sfera nie udostępniła menedżera wzorców deklaracji (IWersjeDeklaracji).");
            }

            List<object> wersje = ((IEnumerable)((dynamic)mgrWersji).Wersje).Cast<object>().ToList();
            object wersja = WersjaDeklaracjiSelector.Wybierz(mgrWersji, wersje, KadryDeklaracjeLogic.IsAdvanceTemplateName, monthEnd, out _);
            if (wersja == null || !TryReadPropertyPath(wersja, "Id", out object wersjaIdObj) || wersjaIdObj is not Guid wersjaId)
            {
                return KadryDeklaracjeLogic.FailedAdvance("Brak wzorca zaliczki miesięcznej od wypłat w tej bazie Nexo.");
            }

            object mgrPodmioty = GetManagerByInterfaceName(sfera, "IPodmioty");
            object mojaFirma = mgrPodmioty == null ? null : ((dynamic)mgrPodmioty).ZnajdzMojaFirme()?.Dane;
            if (mojaFirma == null)
            {
                return KadryDeklaracjeLogic.FailedAdvance("Nie znaleziono własnej firmy (Moja firma) w bazie Nexo.");
            }

            // 3) Utworz -> Wylicz -> Zapisz.
            object bo = ((dynamic)mgrDeklaracji).Utworz();
            try
            {
                MethodInfo wylicz = bo.GetType().GetMethods()
                    .Concat(bo.GetType().GetInterfaces().SelectMany(i => i.GetMethods()))
                    .FirstOrDefault(m => m.Name == "Wylicz" && m.GetParameters().Length == 5);
                if (wylicz == null)
                {
                    return KadryDeklaracjeLogic.FailedAdvance("Nexo nie udostępnia wyliczenia zaliczki (brak metody Wylicz).");
                }

                try
                {
                    wylicz.Invoke(bo, new object[] { mojaFirma, wersjaId, monthStart, monthEnd, null });
                }
                catch (TargetInvocationException ex) when (ex.InnerException != null)
                {
                    return KadryDeklaracjeLogic.FailedAdvance($"Wyliczenie zaliczki nie powiodło się: {ex.InnerException.GetBaseException().Message}");
                }

                object dane = ((dynamic)bo).Dane;
                string name = ReadStringCandidate(dane, "Nazwa");
                decimal amount = ReadDecimalCandidate(dane, "KwotaZobowiazania") ?? 0m;

                bool saved = ((dynamic)bo).Zapisz();
                if (!saved)
                {
                    string errors = KadryDeklaracjeLogic.FormatErrors(ReadErrors(bo));
                    return KadryDeklaracjeLogic.FailedAdvance(string.IsNullOrWhiteSpace(errors) ? "Nexo nie zapisało zaliczki (bez opisu błędu)." : errors);
                }

                return KadryDeklaracjeLogic.PresentAdvance(KadryDeklaracjeItemStatus.Created, name, amount, withheld);
            }
            finally
            {
                try { (bo as IDisposable)?.Dispose(); } catch { /* sprzątanie - wyniku nie psujemy */ }
            }
        }

        /// <summary>Bledy jest jawną implementacją interfejsu obiektu biznesowego - przez dynamic niewidoczne.</summary>
        private static IEnumerable ReadErrors(object bo)
        {
            PropertyInfo property = bo.GetType().GetInterfaces().Select(i => i.GetProperty("Bledy")).FirstOrDefault(p => p != null);
            return property?.GetValue(bo) as IEnumerable;
        }
    }
}
