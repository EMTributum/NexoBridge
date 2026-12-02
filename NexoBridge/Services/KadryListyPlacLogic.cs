using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NexoBridge.Models;

namespace NexoBridge.Services
{
    /// <summary>Wynik pracy silnika naliczania wynagrodzeń (bez typów Sfery - da się testować bez logowania).</summary>
    internal sealed class KadryListyPlacOutcome
    {
        /// <summary>IMenadzerNaliczaniaWynagrodzen.DaneKompletne po ustawieniu automatu i miesiąca.</summary>
        public bool DataComplete { get; set; }

        /// <summary>NaliczWynagrodzenia() zostało wywołane do końca.</summary>
        public bool Executed { get; set; }

        public string ErrorCode { get; set; }
        public string ErrorMessage { get; set; }
    }

    /// <summary>Zbiera zdarzenia NaliczonoWynagrodzenie (raz na listę, raz na osobę / umowę).</summary>
    internal sealed class KadryListyPlacCollector
    {
        private readonly object _lock = new object();
        private readonly List<KadryListyPlacFailure> _failures = new List<KadryListyPlacFailure>();
        private int _succeeded;

        public int Succeeded { get { lock (_lock) { return _succeeded; } } }

        public List<KadryListyPlacFailure> Failures { get { lock (_lock) { return _failures.ToList(); } } }

        public void Add(string employee, string contract, string list, bool success, string description)
        {
            lock (_lock)
            {
                if (success)
                {
                    // Zdarzenie listy (bez osoby) nie jest wypłatą - listy czytamy z bazy.
                    if (!string.IsNullOrWhiteSpace(employee))
                    {
                        _succeeded++;
                    }
                    return;
                }

                _failures.Add(new KadryListyPlacFailure
                {
                    Employee = Clean(employee),
                    Contract = Clean(contract),
                    List = Clean(list),
                    Description = Clean(description) ?? "Gratyfikant nie podał opisu błędu.",
                });
            }
        }

        private static string Clean(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>Czysta logika naliczania list płac: klasyfikacja błędów, składanie wyniku, pilnowanie pliku Sledz.xsd.</summary>
    internal static class KadryListyPlacLogic
    {
        public const int MaxWarnings = 20;
        public const int MaxMessageLength = 500;

        public const string LockedMessage = "W Nexo trwa teraz naliczanie wynagrodzeń w tej firmie – spróbuj za chwilę.";
        public const string NothingExistingMessage = "Listy płac i rachunki za ten miesiąc już istnieją w Gratyfikancie – nie ma czego naliczyć.";
        public const string NothingAtAllMessage = "Gratyfikant nie ma czego naliczyć za ten miesiąc (brak umów lub definicji list obowiązujących w tym miesiącu).";
        public const string NothingCreatedMessage = "Naliczanie nie utworzyło żadnej listy.";
        public const string AllFailedMessage = "Gratyfikant nie naliczył żadnej wypłaty ani rachunku – szczegóły przy osobach.";

        /// <summary>Plik schematu śledzenia, którego silnik naliczania potrzebuje obok exe.</summary>
        public static readonly string SledzSchemaRelativePath = Path.Combine("Schemas", "Sledz.xsd");

        public static bool IsLockException(Exception exception)
        {
            for (Exception current = exception; current != null; current = current.InnerException)
            {
                string name = current.GetType().Name;
                if (name.IndexOf("AppLock", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("LockNotAcquired", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Kod i komunikat dla wyjątku rzuconego przez silnik naliczania (po udanym logowaniu do Sfery).</summary>
        public static (string Code, string Message) ClassifyEngineException(Exception exception)
        {
            if (IsLockException(exception))
            {
                return (KadryListyPlacErrorCode.Locked, LockedMessage);
            }

            string detail = Truncate(exception.GetBaseException().Message, MaxMessageLength);
            return (KadryListyPlacErrorCode.EngineError, $"Błąd silnika naliczania w Gratyfikancie: {detail}");
        }

        /// <summary>Pilnuje pliku Sledz.xsd przed naliczaniem. Wzorzec leży w NexoDLLs\Schemas (razem z resztą schematów nexo),
        /// a silnik czyta go obok exe - brakującą albo inną kopię obok exe odtwarzamy ze wzorca.
        /// Zwraca null, gdy plik jest na miejscu, inaczej komunikat błędu.</summary>
        public static string EnsureSledzSchema(string baseDirectory)
        {
            string source = Path.Combine(baseDirectory, "NexoDLLs", SledzSchemaRelativePath);
            if (!File.Exists(source))
            {
                return MissingSchemaMessage(source);
            }

            string target = Path.Combine(baseDirectory, SledzSchemaRelativePath);
            if (SameFile(source, target))
            {
                return null;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(source, target, true);
                return null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Równoległe naliczanie innej firmy mogło właśnie skopiować ten sam plik.
                return SameFile(source, target)
                    ? null
                    : $"Nie udało się skopiować pliku Sledz.xsd z {source} do {target}: {Truncate(ex.Message, MaxMessageLength)}";
            }
        }

        private static bool SameFile(string source, string target)
        {
            if (!File.Exists(target))
            {
                return false;
            }

            var s = new FileInfo(source);
            var t = new FileInfo(target);
            return s.Length == t.Length && s.LastWriteTimeUtc == t.LastWriteTimeUtc;
        }

        public static string MissingSchemaMessage(string missingPath)
            => $"Brak pliku {missingPath} – bez niego Gratyfikant nie zapisuje wypłat. Skopiuj tam Sledz.xsd z NexoDLLs\\Schemas w kodzie NexoBridge.";

        /// <summary>PAYROLL / BILLS / MIXED / EMPTY wg zawartości listy.</summary>
        public static string KindOf(int payoutCount, int billCount)
        {
            if (payoutCount > 0 && billCount > 0) return "MIXED";
            if (payoutCount > 0) return "PAYROLL";
            if (billCount > 0) return "BILLS";
            return "EMPTY";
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

        /// <summary>Składa wynik z tego, co zgłosił silnik (zdarzenia, ostrzeżenia) i stanu list przed / po naliczaniu.
        /// listsAfter = null oznacza, że stanu po naliczaniu nie udało się odczytać.</summary>
        public static KadryListyPlacResult BuildResult(
            KadryListyPlacOutcome outcome,
            ISet<int> idsBefore,
            List<KadryListyPlacList> listsAfter,
            KadryListyPlacCollector collector,
            IEnumerable<string> warnings)
        {
            var result = new KadryListyPlacResult
            {
                SucceededCount = collector.Succeeded,
                Failures = collector.Failures,
                Warnings = NormalizeMessages(warnings),
            };

            if (listsAfter != null)
            {
                foreach (KadryListyPlacList list in listsAfter)
                {
                    list.Created = !idsBefore.Contains(list.Id);
                    list.Kind = KindOf(list.PayoutCount, list.BillCount);
                }

                result.Lists = listsAfter;
            }

            bool anyCreated = listsAfter != null ? listsAfter.Any(l => l.Created) : collector.Succeeded > 0;
            bool anyExisting = listsAfter != null && listsAfter.Count > 0;

            if (!string.IsNullOrEmpty(outcome.ErrorCode))
            {
                result.Status = KadryListyPlacStatus.Failed;
                result.ErrorCode = outcome.ErrorCode;
                result.Message = outcome.ErrorMessage;
                return result;
            }

            if (!outcome.DataComplete)
            {
                result.Status = KadryListyPlacStatus.NothingToDo;
                result.Message = anyExisting ? NothingExistingMessage : NothingAtAllMessage;
                return result;
            }

            int failureCount = result.Failures.Count;
            if (failureCount == 0)
            {
                if (anyCreated || collector.Succeeded > 0)
                {
                    result.Status = KadryListyPlacStatus.Created;
                }
                else
                {
                    result.Status = KadryListyPlacStatus.NothingToDo;
                    result.Message = anyExisting ? NothingExistingMessage : NothingCreatedMessage;
                }

                return result;
            }

            if (anyCreated || collector.Succeeded > 0)
            {
                result.Status = KadryListyPlacStatus.Partial;
                return result;
            }

            result.Status = KadryListyPlacStatus.Failed;
            result.ErrorCode = KadryListyPlacErrorCode.CalculationFailed;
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
