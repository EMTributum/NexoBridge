using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using NexoBridge.Models;

namespace NexoBridge.Services
{
    /// <summary>Wynik pracy części działającej na Sferze (deklaracje ZUS + zaliczka + błędy ogólne) - bez typów Sfery.</summary>
    internal sealed class KadryDeklaracjeOutcome
    {
        public int ListsCount { get; set; }
        public int UnapprovedListsCount { get; set; }
        public List<KadryDeklaracjeZus> Declarations { get; set; } = new List<KadryDeklaracjeZus>();
        public bool ZusNothingToCreate { get; set; }
        public string ZusError { get; set; }
        public KadryDeklaracjeAdvance Advance { get; set; }

        public string ErrorCode { get; set; }
        public string ErrorMessage { get; set; }
    }

    /// <summary>Czysta logika kroku "Deklaracje ZUS i zaliczka PIT": rozpoznanie istniejących deklaracji, wynagrodzenie płatnika,
    /// składanie wyniku. Nic tu nie zależy od Sfery, więc da się testować.</summary>
    internal static class KadryDeklaracjeLogic
    {
        public const string AdvanceNamePrefix = "Zaliczka miesięczna od wypłat";

        /// <summary>RodzajDeklaracji deklaracji rozliczeniowej ZUS (DRA + RCA/RZA + RSA).</summary>
        public const int SettlementKind = 1;

        public const int MaxWarnings = 20;
        public const int MaxMessageLength = 500;

        public const string UnapprovedMessage = "Za ten miesiąc są niezatwierdzone listy płac lub rachunki – zatwierdź je w Gratyfikancie. Robot niczego nie utworzył.";
        public const string NothingToDoMessage = "Nic nowego do utworzenia – deklaracja ZUS i zaliczka są już utworzone albo nie ma czego tworzyć (szczegóły niżej).";
        public const string AllFailedMessage = "Nexo nie utworzyło deklaracji – szczegóły niżej.";

        /// <summary>Deklaracja rozliczeniowa ZUS (rodzaj 1).</summary>
        public static bool IsSettlementKind(int? kind) => kind == SettlementKind;

        /// <summary>Zaliczka od wypłat o okresie zaczynającym się w miesiącu (nazwa zaczyna się od "Zaliczka miesięczna od wypłat").</summary>
        public static bool IsAdvanceForMonth(string name, DateTime? periodStart, DateTime monthStart)
            => IsAdvanceTemplateName(name)
               && periodStart.HasValue
               && periodStart.Value >= monthStart
               && periodStart.Value < monthStart.AddMonths(1);

        public static bool IsAdvanceTemplateName(string name)
            => !string.IsNullOrWhiteSpace(name) && name.StartsWith(AdvanceNamePrefix, StringComparison.OrdinalIgnoreCase);

        /// <summary>Wynagrodzenie płatnika (0,3%) = zaliczki pobrane z list minus kwota do wpłaty.</summary>
        public static decimal PayerFee(decimal withheldFromLists, decimal amountToPay) => withheldFromLists - amountToPay;

        public static KadryDeklaracjeAdvance NoPayoutsAdvance()
            => new KadryDeklaracjeAdvance { Status = KadryDeklaracjeItemStatus.NoPayouts };

        public static KadryDeklaracjeAdvance FailedAdvance(string error)
            => new KadryDeklaracjeAdvance { Status = KadryDeklaracjeItemStatus.Failed, Error = Truncate(error, MaxMessageLength) };

        public static KadryDeklaracjeAdvance PresentAdvance(string status, string name, decimal amountToPay, decimal withheld)
            => new KadryDeklaracjeAdvance
            {
                Status = status,
                Name = name,
                AmountToPay = amountToPay,
                WithheldFromLists = withheld,
                PayerFee = PayerFee(withheld, amountToPay),
            };

        /// <summary>Przeliczenie deklaracji ZUS w Nexo rzuciło wyjątek: deklaracji nie zapisujemy, wynik ZUS = błąd z treścią z Nexo.</summary>
        public static KadryDeklaracjeZus RecalcFailedItem(string payer, string nexoMessage)
            => ZusItem(KadryDeklaracjeItemStatus.Failed, payer, 0m, 0m, 0m, 0, 0,
                "Przeliczenie deklaracji w Nexo nie powiodło się, deklaracji nie zapisano: " + (string.IsNullOrWhiteSpace(nexoMessage) ? "brak opisu błędu" : nexoMessage));

        /// <summary>Czy wolno tworzyć deklaracje: tylko gdy żadna lista wynagrodzeń za miesiąc nie jest niezatwierdzona.
        /// Zwraca false i wynik „niezatwierdzone listy” (zero zapisu w Nexo, bez logowania do Sfery), gdy nie wolno.</summary>
        public static bool TryBlockForUnapprovedLists(KadryDeklaracjeListStats stats, out KadryDeklaracjeOutcome blocked)
        {
            if (stats.UnapprovedCount > 0)
            {
                blocked = new KadryDeklaracjeOutcome { ListsCount = stats.ListsCount, UnapprovedListsCount = stats.UnapprovedCount };
                return true;
            }

            blocked = null;
            return false;
        }

        public static KadryDeklaracjeZus ZusItem(string status, string payer, decimal social, decimal health, decimal laborFunds, int rca, int rsa, string error = null)
            => new KadryDeklaracjeZus
            {
                Payer = payer,
                Status = status,
                Error = Truncate(error, MaxMessageLength),
                Social = social,
                Health = health,
                LaborFunds = laborFunds,
                RcaCount = rca,
                RsaCount = rsa,
            };

        /// <summary>Teksty z listy błędów obiektu biznesowego Sfery (Bledy): ToString każdego błędu + IDataErrorInfo.Error.</summary>
        public static string FormatErrors(IEnumerable errors)
        {
            var lines = new List<string>();
            foreach (object error in errors?.Cast<object>() ?? Enumerable.Empty<object>())
            {
                string text = error?.ToString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    lines.Add(text.Trim());
                }

                if (error is IDataErrorInfo info && !string.IsNullOrWhiteSpace(info.Error))
                {
                    lines.Add(info.Error.Trim());
                }
            }

            return string.Join("; ", lines.Distinct(StringComparer.Ordinal));
        }

        /// <summary>Teksty ostrzeżeń: przycięte, bez pustych i powtórzeń, najwyżej MaxWarnings.</summary>
        public static List<string> NormalizeMessages(IEnumerable<string> messages)
        {
            return (messages ?? Enumerable.Empty<string>())
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .Select(m => Truncate(m.Trim(), MaxMessageLength))
                .Distinct(StringComparer.Ordinal)
                .Take(MaxWarnings)
                .ToList();
        }

        /// <summary>Składa wynik z tego, co zebrała część działająca na Sferze (albo z samego odczytu list, gdy są niezatwierdzone).</summary>
        public static KadryDeklaracjeResult BuildResult(KadryDeklaracjeOutcome outcome, IEnumerable<string> warnings)
        {
            var result = new KadryDeklaracjeResult
            {
                ListsCount = outcome.ListsCount,
                UnapprovedListsCount = outcome.UnapprovedListsCount,
                Declarations = outcome.Declarations,
                ZusNothingToCreate = outcome.ZusNothingToCreate,
                ZusError = Truncate(outcome.ZusError, MaxMessageLength),
                Advance = outcome.Advance,
                Warnings = NormalizeMessages(warnings),
            };

            result.CreatedCount = outcome.Declarations.Count(d => d.Status == KadryDeklaracjeItemStatus.Created)
                                  + (outcome.Advance?.Status == KadryDeklaracjeItemStatus.Created ? 1 : 0);
            result.SkippedCount = outcome.Declarations.Count(d => d.Status == KadryDeklaracjeItemStatus.Skipped)
                                  + (outcome.Advance?.Status == KadryDeklaracjeItemStatus.Skipped ? 1 : 0);
            result.FailedCount = outcome.Declarations.Count(d => d.Status == KadryDeklaracjeItemStatus.Failed)
                                 + (string.IsNullOrEmpty(outcome.ZusError) ? 0 : 1)
                                 + (outcome.Advance?.Status == KadryDeklaracjeItemStatus.Failed ? 1 : 0);

            if (!string.IsNullOrEmpty(outcome.ErrorCode))
            {
                result.Status = KadryDeklaracjeStatus.Failed;
                result.ErrorCode = outcome.ErrorCode;
                result.Message = outcome.ErrorMessage;
                return result;
            }

            if (outcome.UnapprovedListsCount > 0)
            {
                result.Status = KadryDeklaracjeStatus.UnapprovedLists;
                result.Message = UnapprovedMessage;
                return result;
            }

            if (result.FailedCount == 0)
            {
                if (result.CreatedCount > 0)
                {
                    result.Status = KadryDeklaracjeStatus.Created;
                }
                else
                {
                    result.Status = KadryDeklaracjeStatus.NothingToDo;
                    result.Message = NothingToDoMessage;
                }

                return result;
            }

            if (result.CreatedCount > 0)
            {
                result.Status = KadryDeklaracjeStatus.Partial;
                return result;
            }

            result.Status = KadryDeklaracjeStatus.Failed;
            result.ErrorCode = KadryDeklaracjeErrorCode.CalculationFailed;
            result.Message = AllFailedMessage;
            return result;
        }

        public static string Truncate(string text, int maxLength)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxLength) return text;
            return text.Substring(0, maxLength) + "…";
        }
    }
}
