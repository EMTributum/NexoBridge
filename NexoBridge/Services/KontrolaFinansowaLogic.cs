using Microsoft.Data.SqlClient;
using NexoBridge.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace NexoBridge.Services
{
    /// <summary>
    /// Czysta logika "kontroli RZiS i CIT" (bez bazy i sieci): walidacja żądania, mapowanie funkcji składników, wybór pozycji zysku
    /// netto, składanie kont z podpięciami i wyliczonych RZiS z wierszy odczytanych przez KontrolaFinansowaSqlService,
    /// strażnik "tylko SELECT". Most zwraca fakty - żadnych ocen (reguły liczy Klasyfikator).
    /// </summary>
    public static class KontrolaFinansowaLogic
    {
        public const int MinYear = 2000;
        public const int MaxYear = 2100;
        public const int MaxClientDatabases = 400;

        /// <summary>Limit treści żądania (400 baz to ok. 40 KB) - większe odrzuca serwer (413).</summary>
        public const int MaxRequestBodyBytes = 256 * 1024;

        /// <summary>Echo pól nip i databaseName w odpowiedzi jest przycinane (pola z żądania trafiają z powrotem do klienta).</summary>
        public const int MaxNipEchoLength = 40;
        public const int MaxDatabaseNameEchoLength = 200;

        /// <summary>Łączny czas pracy nad jednym żądaniem; klient Klasyfikatora czeka na odpowiedź 600 s (w tym do 60 s w kolejce).</summary>
        public const int RequestBudgetMinutes = 8;

        /// <summary>Jak długo drugie żądanie czeka na zakończenie trwającego odczytu, zanim dostanie 503.</summary>
        public const int GateWaitSeconds = 60;

        /// <summary>Tyle kolejnych baz z przekroczeniem czasu przerywa odczyt pozostałych (serwer SQL nie nadąża).</summary>
        public const int MaxConsecutiveTimeouts = 3;

        /// <summary>Funkcje składnika pozycji RZiS (SkladnikiPolSprawozdanFinansowych2.Funkcja).</summary>
        public static readonly Guid FunctionSaldoWn = new("0bad447c-121d-482f-9ea1-b24752d009a2");
        public static readonly Guid FunctionSaldoMa = new("7f110f5a-f942-4190-a9b8-8e97deb08c40");

        /// <summary>Funkcja kolumny bieżącej (DefinicjeKolumnSprawozdanFinansowych2.Funkcja).</summary>
        public static readonly Guid ColumnCurrent = new("91328b5c-c477-4f45-91c1-8bdb81e0c708");

        public const string FunctionNameSaldoWn = "SALDO_WN";
        public const string FunctionNameSaldoMa = "SALDO_MA";
        public const string FunctionNameOther = "OTHER";

        public const string KindRzis = "RZIS";
        public const string KindCit = "CIT";

        /// <summary>DefinicjeSprawozdanFinansowych2.Typ: 2 = RZiS, 3 = deklaracje PIT/CIT (z podpięciami kont tylko "zaliczki ... CIT").</summary>
        public const int DefinitionTypeRzis = 2;
        public const int DefinitionTypeDeclaration = 3;

        public const string NotApplicableNoTables = "Baza bez tabel Rewizora (księgi, sprawozdania).";
        public const string NotApplicableNoFiscalYear = "Brak roku obrachunkowego obejmującego cały miesiąc.";

        public const string InvalidDatabaseNameText = "Niepoprawna nazwa bazy (oczekiwano technicznej nazwy zaczynającej się od 'Nexo_').";
        public const string BudgetExceededText =
            "Przekroczono łączny czas odczytu (8 min) - ta baza nie została odczytana. Spróbuj ponownie później, najlepiej dla mniejszej liczby baz.";
        public const string ConsecutiveTimeoutsText =
            "Odczyt przerwany po 3 kolejnych przekroczeniach czasu zapytań (serwer SQL nie nadąża albo nie odpowiada) - ta baza nie została odczytana. Spróbuj ponownie później.";
        public const string BusyText = "Odczyt kontroli RZiS i CIT jest już wykonywany przez inne żądanie. Spróbuj ponownie za kilka minut.";

        // "Zysk (strata) netto" (RZiS standardowe, kalkulacyjne, dla małych jednostek) albo "Zysk/strata netto" (dla mikrojednostek).
        private static readonly Regex NetProfitRegex = new(
            @"^Zysk\s*(\(strata\)|/\s*strata)\s+netto", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex ForbiddenSqlRegex = new(
            @"\b(INSERT|UPDATE|DELETE|MERGE|EXEC|EXECUTE|DROP|ALTER|CREATE|TRUNCATE|GRANT|REVOKE|INTO|DBCC|BACKUP|RESTORE|SHUTDOWN|KILL)\b|;",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ------------------------------------------------------------------------------------------------
        // Wiersze odczytane z bazy (wejście składania odpowiedzi)
        // ------------------------------------------------------------------------------------------------

        /// <summary>Wiersz obrotów konta wynikowego (syntetyczne konto Typ 3, Poziom 1).</summary>
        public sealed class TurnoverRow
        {
            public int Id;
            public string Number, Name;
            public decimal DebitYtd, CreditYtd, DebitMonth, CreditMonth;
        }

        /// <summary>Składnik pozycji sprawozdania (podpięcie konta); AccountId = syntetyk, do którego należy konto składnika.</summary>
        public sealed class ComponentRow
        {
            public int InstanceId, FieldId, AccountId;
            public string FieldSymbol, FieldName, AccountNumber;
            public Guid Function;
            public bool Plus;
        }

        /// <summary>Wyliczone sprawozdanie RZiS (nagłówek).</summary>
        public sealed class ComputedRow
        {
            public int Id, DefinitionId;
            public int? InstanceId;
            public string DefinitionName;
            public DateTime? From, To, ComputedOn;
        }

        /// <summary>Wartość pozycji wyliczonego RZiS w kolumnie bieżącej.</summary>
        public sealed class ValueRow
        {
            public int ReportId, FieldId;
            public string Symbol, Name, Code;
            public decimal? Value;
        }

        // ------------------------------------------------------------------------------------------------
        // Żądanie
        // ------------------------------------------------------------------------------------------------

        /// <summary>Komunikat błędu 400 albo null, gdy żądanie jest poprawne (rok, miesiąc, lista baz do limitu).</summary>
        public static string ValidateRequest(KzfReadRequest request)
        {
            if (request == null || request.PeriodYear < MinYear || request.PeriodYear > MaxYear || request.PeriodMonth < 1 || request.PeriodMonth > 12)
            {
                return "Niepoprawny rok/miesiąc okresu (periodYear / periodMonth).";
            }

            if (request.ClientDatabases == null || request.ClientDatabases.Count > MaxClientDatabases)
            {
                return $"Brak listy baz klientów (clientDatabases) albo więcej niż {MaxClientDatabases} pozycji.";
            }

            return null;
        }

        /// <summary>Pozycja żądania w kolejności odpowiedzi; ReadKey (nazwa bazy wielkimi literami) mają tylko poprawne nazwy - baza o tym
        /// kluczu jest czytana raz, a wynik kopiowany dla każdego NIP-u. Niepoprawna nazwa (null, pusta, bez prefiksu Nexo_) to osobny wpis FAILED.</summary>
        public sealed class PlannedEntry
        {
            public KadryClientDatabase Client;
            public string ReadKey;
        }

        /// <summary>
        /// Plan odczytu: każdy żądany NIP dostaje swój wpis w odpowiedzi, w kolejności żądania. Powtórzenie tej samej pary (NIP, baza -
        /// bez rozróżniania wielkości liter i spacji) jest pomijane. Wpisy z niepoprawną nazwą bazy (także null) zostają osobno.
        /// </summary>
        public static List<PlannedEntry> PlanEntries(IEnumerable<KadryClientDatabase> requested)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var plan = new List<PlannedEntry>();
            foreach (var client in requested)
            {
                string name = client?.DatabaseName?.Trim();
                if (!GratyfikantReadOnlyAccess.IsValidDatabaseName(name))
                {
                    plan.Add(new PlannedEntry { Client = client, ReadKey = null });
                    continue;
                }

                string key = name.ToUpperInvariant();
                if (seen.Add((client.Nip ?? string.Empty).Trim() + "\u0001" + key))
                {
                    plan.Add(new PlannedEntry { Client = client, ReadKey = key });
                }
            }
            return plan;
        }

        /// <summary>Przycina echo pola z żądania do max znaków (bez rozcinania pary zastępczej UTF-16).</summary>
        public static string Echo(string value, int max)
        {
            if (value == null || value.Length <= max) return value;
            int length = char.IsHighSurrogate(value[max - 1]) ? max - 1 : max;
            return value.Substring(0, length);
        }

        /// <summary>Pusty wynik dla pozycji żądania (nip i nazwa bazy przycięte jak w echo odpowiedzi).</summary>
        public static KzfClientResult NewResult(KadryClientDatabase client) => new()
        {
            Nip = Echo(client?.Nip, MaxNipEchoLength),
            DatabaseName = Echo(client?.DatabaseName, MaxDatabaseNameEchoLength),
        };

        /// <summary>Kopiuje wynik odczytu bazy do wpisu innego NIP-u tej samej bazy (nip i nazwa zostają z wpisu docelowego).
        /// Zawartość (listy, rok obrachunkowy) jest współdzielona - po odczycie nikt jej nie zmienia.</summary>
        public static void CopyOutcome(KzfClientResult from, KzfClientResult to)
        {
            to.Status = from.Status;
            to.Error = from.Error;
            to.FiscalYear = from.FiscalYear;
            to.AnalysisFrom = from.AnalysisFrom;
            to.AnalysisTo = from.AnalysisTo;
            to.Statements = from.Statements;
            to.ComputedRzis = from.ComputedRzis;
            to.LatestComputedRzis = from.LatestComputedRzis;
            to.Accounts = from.Accounts;
            to.TaxDeclarations = from.TaxDeclarations;
            to.ReadAt = from.ReadAt;
        }

        /// <summary>Przekroczenie czasu zapytania albo połączenia z serwerem SQL (SqlException z numerem -2 albo TimeoutException).</summary>
        public static bool IsTimeout(Exception ex)
        {
            var baseException = ex?.GetBaseException();
            return baseException is TimeoutException || (baseException is SqlException sql && sql.Number == -2);
        }

        /// <summary>
        /// Stan jednego żądania: po MaxConsecutiveTimeouts kolejnych bazach z przekroczeniem czasu albo po wyczerpaniu łącznego czasu
        /// pozostałe bazy nie są czytane (FAILED z powodem w AbortReason). Udany odczyt (także NOT_APPLICABLE) i błąd inny niż
        /// przekroczenie czasu zerują licznik.
        /// </summary>
        public sealed class ReadGuard
        {
            private int consecutiveTimeouts;

            public string AbortReason { get; private set; }

            public bool Aborted => AbortReason != null;

            public void RecordSuccess() => consecutiveTimeouts = 0;

            public void RecordFailure(bool timedOut)
            {
                if (!timedOut)
                {
                    consecutiveTimeouts = 0;
                    return;
                }

                if (++consecutiveTimeouts >= MaxConsecutiveTimeouts) AbortReason ??= ConsecutiveTimeoutsText;
            }

            public void AbortBudgetExceeded() => AbortReason ??= BudgetExceededText;
        }

        // ------------------------------------------------------------------------------------------------
        // Mapowania i daty
        // ------------------------------------------------------------------------------------------------

        /// <summary>SALDO_WN / SALDO_MA albo OTHER (wtedy sens ma functionId).</summary>
        public static string FunctionName(Guid function) =>
            function == FunctionSaldoWn ? FunctionNameSaldoWn : function == FunctionSaldoMa ? FunctionNameSaldoMa : FunctionNameOther;

        /// <summary>Rodzaj instancji sprawozdania w odpowiedzi (RZIS dla Typ 2, CIT dla pozostałych wybranych zapytaniem).</summary>
        public static string StatementKind(int definitionType) => definitionType == DefinitionTypeRzis ? KindRzis : KindCit;

        public static bool IsNetProfitName(string name) => !string.IsNullOrWhiteSpace(name) && NetProfitRegex.IsMatch(name.Trim());

        public static string DateText(DateTime? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        /// <summary>Czas przeliczony na UTC (Local i Unspecified traktowane jako czas lokalny serwera) jako "RRRR-MM-DDTHH:mm:ssZ".</summary>
        public static string UtcText(DateTime value) => value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        /// <summary>Guid z wartości kolumny; NULL albo wartość nieczytelna daje Guid.Empty (funkcja OTHER), nie błąd całej bazy.</summary>
        public static Guid ToGuidOrEmpty(object value) => value switch
        {
            Guid guid => guid,
            string text when Guid.TryParse(text, out Guid parsed) => parsed,
            _ => Guid.Empty,
        };

        public static DateTime LastDayOfMonth(int year, int month) => new DateTime(year, month, 1).AddMonths(1).AddDays(-1);

        // ------------------------------------------------------------------------------------------------
        // Składanie odpowiedzi
        // ------------------------------------------------------------------------------------------------

        /// <summary>Konta z obrotami i ich podpięciami. Kolejność kont i podpięć jak na wejściu (zapytania sortują po numerze, id).</summary>
        public static List<KzfAccount> BuildAccounts(IEnumerable<TurnoverRow> turnovers, IReadOnlyCollection<ComponentRow> components)
        {
            var byAccount = components.ToLookup(c => c.AccountId);
            return turnovers.Select(t => new KzfAccount
            {
                Id = t.Id,
                Number = t.Number,
                Name = t.Name,
                DebitYtd = t.DebitYtd,
                CreditYtd = t.CreditYtd,
                DebitMonth = t.DebitMonth,
                CreditMonth = t.CreditMonth,
                Assignments = byAccount[t.Id].Select(c => new KzfAssignment
                {
                    InstanceId = c.InstanceId,
                    FieldId = c.FieldId,
                    FieldSymbol = c.FieldSymbol,
                    FieldName = c.FieldName,
                    Function = FunctionName(c.Function),
                    FunctionId = c.Function.ToString(),
                    Plus = c.Plus,
                    ComponentAccountNumber = c.AccountNumber,
                }).ToList(),
            }).ToList();
        }

        /// <summary>
        /// Wyliczone RZiS (w podanej kolejności) z pozycjami kolumny bieżącej: pozycje z wartością różną od 0 oraz pozycje, które mają
        /// składniki w instancji RZiS. netProfit = pozycja zysku netto (pierwsza według id pola) albo null, gdy jej brak lub nie ma wartości.
        /// </summary>
        public static List<KzfComputedRzis> BuildComputedRzis(
            IEnumerable<ComputedRow> computed, IReadOnlyCollection<ValueRow> values, IReadOnlyCollection<ComponentRow> components)
        {
            var valuesByReport = values.ToLookup(v => v.ReportId);
            var result = new List<KzfComputedRzis>();
            foreach (var row in computed)
            {
                var withComponents = row.InstanceId == null
                    ? new HashSet<int>()
                    : components.Where(c => c.InstanceId == row.InstanceId.Value).Select(c => c.FieldId).ToHashSet();
                var rows = valuesByReport[row.Id].OrderBy(v => v.FieldId).ToList();

                var profit = rows.FirstOrDefault(v => IsNetProfitName(v.Name));
                var positions = rows
                    .Where(v => (v.Value ?? 0m) != 0m || withComponents.Contains(v.FieldId))
                    .Select(v => new KzfPosition { FieldId = v.FieldId, Symbol = v.Symbol, Name = v.Name, Value = v.Value ?? 0m })
                    .ToList();

                result.Add(new KzfComputedRzis
                {
                    Id = row.Id,
                    DefinitionId = row.DefinitionId,
                    InstanceId = row.InstanceId,
                    DefinitionName = row.DefinitionName,
                    PeriodFrom = DateText(row.From),
                    PeriodTo = DateText(row.To),
                    ComputedOn = DateText(row.ComputedOn),
                    NetProfit = profit?.Value,
                    IncomeTaxPosition = ReadIncomeTaxPosition(row.DefinitionName, rows),
                    Positions = positions,
                });
            }
            return result;
        }

        private static KzfPosition ReadIncomeTaxPosition(string definitionName, IReadOnlyList<ValueRow> rows)
        {
            string variant = SprawozdaniaLogic.RozpoznajOdmiane(false, definitionName);
            var codesByPosition = SprawozdaniaLogic.KodyPozycji(false, variant);
            var matches = Array.Empty<ValueRow>();
            if (codesByPosition != null && codesByPosition.TryGetValue("podatek_dochodowy", out var codes))
                matches = rows.Where(v => codes.Contains(v.Code?.Trim(), StringComparer.OrdinalIgnoreCase)).ToArray();

            if (matches.Length == 0)
                matches = rows.Where(v => string.Equals(v.Name?.Trim(), "Podatek dochodowy", StringComparison.OrdinalIgnoreCase)).ToArray();

            if (matches.Length != 1 || matches[0].Value is not decimal value)
                return null;

            var field = matches[0];
            return new KzfPosition { FieldId = field.FieldId, Symbol = field.Symbol, Name = field.Name, Value = value };
        }

        public static KzfLatestRzis BuildLatestRzis(ComputedRow row) => row == null ? null : new KzfLatestRzis
        {
            Id = row.Id,
            DefinitionId = row.DefinitionId,
            InstanceId = row.InstanceId,
            PeriodFrom = DateText(row.From),
            PeriodTo = DateText(row.To),
            ComputedOn = DateText(row.ComputedOn),
        };

        /// <summary>Wynik bez danych: FAILED (stały tekst błędu) albo NOT_APPLICABLE (powód). Czyści wszystko poza nip, bazą i czasem odczytu.</summary>
        public static void MarkEmpty(KzfClientResult item, string status, string error)
        {
            item.Status = status;
            item.Error = error;
            item.FiscalYear = null;
            item.AnalysisFrom = null;
            item.AnalysisTo = null;
            item.Statements = new();
            item.ComputedRzis = new();
            item.LatestComputedRzis = null;
            item.Accounts = new();
            item.TaxDeclarations = new();
        }

        // ------------------------------------------------------------------------------------------------
        // Strażnik SQL
        // ------------------------------------------------------------------------------------------------

        /// <summary>Przepuszcza wyłącznie pojedynczy SELECT (bez słów kluczowych zapisu i bez ';').</summary>
        public static bool IsReadOnlySelect(string sql)
        {
            string trimmed = (sql ?? string.Empty).Trim();
            return trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && !ForbiddenSqlRegex.IsMatch(trimmed);
        }
    }
}
