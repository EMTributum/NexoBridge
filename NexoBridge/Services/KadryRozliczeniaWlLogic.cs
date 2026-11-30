using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using NexoBridge.Models;

namespace NexoBridge.Services
{
    /// <summary>Podstawa składek z wpisu ubezpieczenia (UstawieniaPodstawySkladek) - bez typów Sfery.</summary>
    internal sealed class KadryRozliczeniaWlBase
    {
        /// <summary>1 = emerytalna i rentowa, 2 = chorobowa (jak w Nexo).</summary>
        public int Type { get; set; }
        public DateTime ValidFrom { get; set; }
        public decimal Value { get; set; }
    }

    /// <summary>Wpis ubezpieczenia właścicielskiego ZUS (UbezpieczenieWlascicielskieZus) - bez typów Sfery, żeby logikę dało się testować.</summary>
    internal sealed class KadryRozliczeniaWlInsurance
    {
        public int Id { get; set; }
        public int PersonId { get; set; }

        /// <summary>Id podmiotu osoby (Osoba.Podmiot.Id) - po nim rozpoznajemy istniejące naliczenia. Null = nie udało się ustalić.</summary>
        public int? SubjectId { get; set; }

        public string PersonName { get; set; }
        public DateTime ValidFrom { get; set; }
        public bool Vacation { get; set; }
        public bool Suspended { get; set; }
        public List<KadryRozliczeniaWlBase> Bases { get; set; } = new List<KadryRozliczeniaWlBase>();
    }

    /// <summary>Wynik pracy części działającej na Sferze (osoby + ostrzeżenia + ewentualny błąd ogólny).</summary>
    internal sealed class KadryRozliczeniaWlOutcome
    {
        public List<KadryRozliczeniaWlPerson> People { get; set; } = new List<KadryRozliczeniaWlPerson>();

        /// <summary>Brak ubezpieczeń właścicielskich ważnych w miesiącu (np. spółka) - zwykły status informacyjny.</summary>
        public bool NoInsurances { get; set; }

        public string ErrorCode { get; set; }
        public string ErrorMessage { get; set; }
    }

    /// <summary>Czysta logika zbiorczego naliczania składek ZUS właścicieli: wybór wpisów, rozpoznanie istniejących naliczeń,
    /// mapowanie składników na składki, ostrzeżenie o braku podstaw, składanie wyniku.</summary>
    internal static class KadryRozliczeniaWlLogic
    {
        public const int MaxWarnings = 20;
        public const int MaxMessageLength = 500;

        public const string NoInsurancesMessage = "Nic do naliczenia: brak wspólników lub osób współpracujących z ubezpieczeniem ZUS.";
        public const string AllExistMessage = "Składki ZUS właścicieli za ten miesiąc są już naliczone – nie ma czego naliczyć.";
        public const string AllFailedMessage = "Nexo nie naliczyło składek żadnej osoby – szczegóły przy osobach.";
        public const string SubjectUnknownMessage = "Nie udało się ustalić podmiotu osoby w Nexo – pominięto, żeby nie zdublować naliczenia.";
        public const string NotCalculatedMessage = "Nexo nie zwróciło naliczenia dla tej osoby.";

        /// <summary>Dla każdej osoby najnowszy wpis ubezpieczenia ważny w miesiącu (WazneOd &lt;= koniec miesiąca) - jak reguła nexo.</summary>
        public static List<KadryRozliczeniaWlInsurance> SelectLatestPerPerson(IEnumerable<KadryRozliczeniaWlInsurance> all, DateTime monthEnd)
        {
            return (all ?? Enumerable.Empty<KadryRozliczeniaWlInsurance>())
                .Where(u => u.ValidFrom <= monthEnd)
                .GroupBy(u => u.PersonId)
                .Select(g => g.OrderByDescending(u => u.ValidFrom).ThenByDescending(u => u.Id).First())
                .OrderBy(u => u.PersonName, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(u => u.Id)
                .ToList();
        }

        /// <summary>true = osoba ma już naliczenie za miesiąc. Naliczenie wskazuje wspólnika przez PodmiotHistoria (wersję kartoteki),
        /// więc istniejące naliczenia są podane jako Id podmiotów, dla których jest ta historia.</summary>
        public static bool IsAlreadyCalculated(KadryRozliczeniaWlInsurance insurance, ISet<int> existingSubjectIds)
            => insurance.SubjectId.HasValue && existingSubjectIds.Contains(insurance.SubjectId.Value);

        public static KadryRozliczeniaWlPerson SkippedPerson(string name)
            => new KadryRozliczeniaWlPerson { Name = name, Status = KadryRozliczeniaWlPersonStatus.Skipped };

        public static KadryRozliczeniaWlPerson FailedPerson(string name, string error)
            => new KadryRozliczeniaWlPerson { Name = name, Status = KadryRozliczeniaWlPersonStatus.Failed, Error = Truncate(error, MaxMessageLength) };

        /// <summary>Składa osobę ze statusem CREATED z kwot odczytanych z naliczenia (sumy z BO, składniki z Dane.Skladniki).</summary>
        public static KadryRozliczeniaWlPerson CreatedPerson(string name, IEnumerable<KadryRozliczeniaWlComponent> components,
            decimal social, decimal health, decimal toPay)
        {
            var person = new KadryRozliczeniaWlPerson
            {
                Name = name,
                Status = KadryRozliczeniaWlPersonStatus.Created,
                Social = social,
                Health = health,
                ToPay = toPay,
                Components = (components ?? Enumerable.Empty<KadryRozliczeniaWlComponent>()).ToList(),
            };

            // Dopasowanie DOKŁADNE do nazw rodzajów składników z Nexo (po Normalize). Wszystko inne - "Podstawa składki ...",
            // "Składka zdrowotna ...", "Dochód ...", "Przychód ...", "Odliczenie ..." - jest pomijane (to nie składki w rozbiciu).
            foreach (KadryRozliczeniaWlComponent component in person.Components)
            {
                switch (Normalize(component.Name))
                {
                    case "skladka emerytalna": person.Pension += component.Amount; break;
                    case "skladka rentowa": person.Disability += component.Amount; break;
                    case "skladka chorobowa": person.Sickness += component.Amount; break;
                    case "skladka wypadkowa": person.Accident += component.Amount; break;
                    case "skladka fundusz pracy": person.LaborFund += component.Amount; break;
                    case "skladka fundusz gwarantowanych swiadczen pracowniczych": person.Fgsp += component.Amount; break;
                }
            }

            return person;
        }

        /// <summary>Małe litery, bez polskich znaków i nadmiarowych spacji - żeby nazwy rodzajów składników z Nexo dało się rozpoznać.</summary>
        public static string Normalize(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var sb = new StringBuilder(text.Length);
            foreach (char c in text.Trim().ToLowerInvariant())
            {
                switch (c)
                {
                    case 'ą': sb.Append('a'); break;
                    case 'ć': sb.Append('c'); break;
                    case 'ę': sb.Append('e'); break;
                    case 'ł': sb.Append('l'); break;
                    case 'ń': sb.Append('n'); break;
                    case 'ó': sb.Append('o'); break;
                    case 'ś': sb.Append('s'); break;
                    case 'ź':
                    case 'ż': sb.Append('z'); break;
                    default: sb.Append(char.IsWhiteSpace(c) ? ' ' : c); break;
                }
            }

            return string.Join(" ", sb.ToString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
        }

        /// <summary>Czy w ubezpieczeniu jest podstawa składki emerytalnej i rentowej (typ 1) na rok miesiąca: wpis ważny od dnia w tym roku
        /// (najpóźniej do końca miesiąca) z kwotą &gt; 0. Nexo wymaga podstaw osobno na każdy rok i nie zgłasza ich braku.</summary>
        public static bool HasPensionBase(KadryRozliczeniaWlInsurance insurance, int year, DateTime monthEnd)
            => insurance.Bases.Any(b => b.Type == 1 && b.Value > 0m && b.ValidFrom.Year == year && b.ValidFrom <= monthEnd);

        /// <summary>Ostrzeżenie dla naliczenia, w którym składki społeczne wyszły 0 zł przy braku podstawy, choć ubezpieczenie nie ma
        /// wakacji składkowych ani zawieszenia działalności. Zwraca null, gdy ostrzeżenie się nie należy.</summary>
        public static string ZeroSocialWarning(KadryRozliczeniaWlPerson person, KadryRozliczeniaWlInsurance insurance, int year, DateTime monthEnd)
        {
            if (person.Status != KadryRozliczeniaWlPersonStatus.Created
                || person.Social != 0m
                || insurance.Vacation
                || insurance.Suspended
                || HasPensionBase(insurance, year, monthEnd))
            {
                return null;
            }

            return $"{person.Name}: składki społeczne 0 zł – sprawdź w Nexo podstawy składek w ubezpieczeniu właściciela na {year.ToString(CultureInfo.InvariantCulture)} (Nexo nie zgłasza ich braku)";
        }

        /// <summary>Ostrzeżenie, gdy rozbicie składek społecznych (emerytalna + rentowa + chorobowa + wypadkowa) nie zgadza się z sumą z Nexo -
        /// czyli nazwy rodzajów składników nie zostały rozpoznane w całości. Suma społeczna i zdrowotna pozostają wiarygodne.</summary>
        public static string BreakdownMismatchWarning(KadryRozliczeniaWlPerson person)
        {
            if (person.Status != KadryRozliczeniaWlPersonStatus.Created || person.Social == 0m)
            {
                return null;
            }

            decimal parts = person.Pension + person.Disability + person.Sickness + person.Accident;
            return Math.Abs(parts - person.Social) <= 0.01m
                ? null
                : $"{person.Name}: rozbicie składek społecznych może być niepełne (nie rozpoznano wszystkich składników z Nexo) – sprawdź kwoty w Nexo";
        }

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

        /// <summary>Składa wynik z osób i ostrzeżeń zebranych przez część działającą na Sferze.</summary>
        public static KadryRozliczeniaWlResult BuildResult(KadryRozliczeniaWlOutcome outcome, IEnumerable<string> warnings)
        {
            var result = new KadryRozliczeniaWlResult
            {
                People = outcome.People,
                Warnings = NormalizeMessages(warnings),
                CreatedCount = outcome.People.Count(p => p.Status == KadryRozliczeniaWlPersonStatus.Created),
                SkippedCount = outcome.People.Count(p => p.Status == KadryRozliczeniaWlPersonStatus.Skipped),
                FailedCount = outcome.People.Count(p => p.Status == KadryRozliczeniaWlPersonStatus.Failed),
            };

            if (!string.IsNullOrEmpty(outcome.ErrorCode))
            {
                result.Status = KadryRozliczeniaWlStatus.Failed;
                result.ErrorCode = outcome.ErrorCode;
                result.Message = outcome.ErrorMessage;
                return result;
            }

            if (outcome.NoInsurances || outcome.People.Count == 0)
            {
                result.Status = KadryRozliczeniaWlStatus.NothingToDo;
                result.Message = NoInsurancesMessage;
                return result;
            }

            if (result.FailedCount == 0)
            {
                if (result.CreatedCount > 0)
                {
                    result.Status = KadryRozliczeniaWlStatus.Created;
                }
                else
                {
                    result.Status = KadryRozliczeniaWlStatus.NothingToDo;
                    result.Message = AllExistMessage;
                }

                return result;
            }

            if (result.CreatedCount > 0)
            {
                result.Status = KadryRozliczeniaWlStatus.Partial;
                return result;
            }

            result.Status = KadryRozliczeniaWlStatus.Failed;
            result.ErrorCode = KadryRozliczeniaWlErrorCode.CalculationFailed;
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
