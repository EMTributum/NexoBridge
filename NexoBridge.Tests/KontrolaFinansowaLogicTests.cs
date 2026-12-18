using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using NexoBridge.Models;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Kontrola RZiS i CIT (POST /api/kzm/finanse): walidacja zadania, mapowanie funkcji skladnikow, wybor pozycji zysku netto,
    // skladanie kont z podpieciami i wyliczonych RZiS, ksztalt JSON oraz straznik "tylko SELECT". Bez SQL
    // (zapytania sprawdzone w NexoBridgeKonsola --kzf i kontrola mostu --kzf-bridge-check na zywych bazach).
    public class KontrolaFinansowaLogicTests
    {
        private static readonly Guid FnWn = new("0bad447c-121d-482f-9ea1-b24752d009a2");
        private static readonly Guid FnMa = new("7f110f5a-f942-4190-a9b8-8e97deb08c40");
        private static readonly Guid FnOther = new("9aa7d3e5-0000-0000-0000-000000000000");

        // ---- walidacja zadania

        private static KzfReadRequest Request(int year = 2026, int month = 11, int databases = 1) => new()
        {
            PeriodYear = year,
            PeriodMonth = month,
            ClientDatabases = Enumerable.Range(0, databases).Select(i => new KadryClientDatabase { Nip = "123", DatabaseName = "Nexo_Firma" + i }).ToList(),
        };

        [Fact]
        public void ValidateRequest_AcceptsCorrectRequest()
        {
            Assert.Null(KontrolaFinansowaLogic.ValidateRequest(Request()));
            Assert.Null(KontrolaFinansowaLogic.ValidateRequest(Request(databases: 0)));
            Assert.Null(KontrolaFinansowaLogic.ValidateRequest(Request(databases: KontrolaFinansowaLogic.MaxClientDatabases)));
        }

        [Theory]
        [InlineData(1999, 5)]
        [InlineData(2101, 5)]
        [InlineData(2026, 0)]
        [InlineData(2026, 13)]
        [InlineData(0, 0)]
        public void ValidateRequest_RejectsWrongPeriod(int year, int month)
        {
            Assert.NotNull(KontrolaFinansowaLogic.ValidateRequest(Request(year, month)));
        }

        [Fact]
        public void ValidateRequest_RejectsMissingRequestMissingListAndTooManyDatabases()
        {
            Assert.NotNull(KontrolaFinansowaLogic.ValidateRequest(null));
            Assert.NotNull(KontrolaFinansowaLogic.ValidateRequest(new KzfReadRequest { PeriodYear = 2026, PeriodMonth = 11, ClientDatabases = null }));
            Assert.NotNull(KontrolaFinansowaLogic.ValidateRequest(Request(databases: KontrolaFinansowaLogic.MaxClientDatabases + 1)));
        }

        // ---- plan odczytu: jeden wpis na kazdy zadany NIP, baza czytana raz

        [Fact]
        public void PlanEntries_EveryNipGetsItsOwnEntryAndSameDatabaseHasOneReadKeyIgnoringCaseAndSpaces()
        {
            var list = new List<KadryClientDatabase>
            {
                new() { Nip = "1", DatabaseName = "Nexo_A" },
                new() { Nip = "2", DatabaseName = " nexo_a " },
                new() { Nip = "3", DatabaseName = "Nexo_B" },
                new() { Nip = "4", DatabaseName = "NEXO_B" },
            };

            var plan = KontrolaFinansowaLogic.PlanEntries(list);

            Assert.Equal(new[] { "1", "2", "3", "4" }, plan.Select(e => e.Client.Nip).ToArray());
            Assert.Equal(new[] { "NEXO_A", "NEXO_A", "NEXO_B", "NEXO_B" }, plan.Select(e => e.ReadKey).ToArray());
        }

        [Fact]
        public void PlanEntries_RepeatedNipAndDatabasePairIsDroppedButSameNipWithOtherDatabaseIsKept()
        {
            var list = new List<KadryClientDatabase>
            {
                new() { Nip = "1", DatabaseName = "Nexo_A" },
                new() { Nip = " 1 ", DatabaseName = "NEXO_A" },     // ta sama para (po przycieciu i bez wielkosci liter)
                new() { Nip = "1", DatabaseName = "Nexo_B" },       // ten sam NIP, inna baza
                new() { Nip = null, DatabaseName = "Nexo_C" },
                new() { Nip = "", DatabaseName = "Nexo_C" },        // brak NIP-u = ta sama para
            };

            var plan = KontrolaFinansowaLogic.PlanEntries(list);

            Assert.Equal(new[] { "NEXO_A", "NEXO_B", "NEXO_C" }, plan.Select(e => e.ReadKey).ToArray());
        }

        [Fact]
        public void PlanEntries_InvalidNamesKeepEveryEntryAndNoReadKey()
        {
            var list = new List<KadryClientDatabase>
            {
                new() { Nip = "1", DatabaseName = "master" },
                new() { Nip = "1", DatabaseName = "master" },
                new() { Nip = "2", DatabaseName = "Nexo_a\u0001b" },
                new() { Nip = "3", DatabaseName = "" },
                null,
                null,
            };

            var plan = KontrolaFinansowaLogic.PlanEntries(list);

            Assert.Equal(6, plan.Count);
            Assert.All(plan, e => Assert.Null(e.ReadKey));
        }

        [Fact]
        public void PlanEntries_KeepsRequestOrderAndMixesValidAndInvalidEntries()
        {
            var list = new List<KadryClientDatabase>
            {
                new() { Nip = "1", DatabaseName = "Nexo_A" },
                new() { Nip = "2", DatabaseName = "master" },
                new() { Nip = "3", DatabaseName = "Nexo_A" },
            };

            var plan = KontrolaFinansowaLogic.PlanEntries(list);

            Assert.Equal(new[] { "1", "2", "3" }, plan.Select(e => e.Client.Nip).ToArray());
            Assert.Equal(new[] { "NEXO_A", null, "NEXO_A" }, plan.Select(e => e.ReadKey).ToArray());
        }

        [Fact]
        public void CopyOutcome_CopiesDataAndKeepsNipAndDatabaseNameOfTheTargetEntry()
        {
            var source = new KzfClientResult
            {
                Nip = "1", DatabaseName = "Nexo_A", Status = KzfStatus.Ok, FiscalYear = new KzfFiscalYear { Id = 7 }, AnalysisFrom = "2026-01-01",
                AnalysisTo = "2026-11-30", ReadAt = "2026-12-17T10:00:00Z", LatestComputedRzis = new KzfLatestRzis { Id = 5 },
                Accounts = { new KzfAccount { Number = "410" } }, ComputedRzis = { new KzfComputedRzis { Id = 1 } },
                TaxDeclarations = { new KzfTaxDeclaration { Id = 2 } }, Statements = { new KzfStatement { InstanceId = 3 } },
            };
            var target = new KzfClientResult { Nip = "2", DatabaseName = "nexo_a" };

            KontrolaFinansowaLogic.CopyOutcome(source, target);

            Assert.Equal("2", target.Nip);
            Assert.Equal("nexo_a", target.DatabaseName);
            Assert.Equal("OK", target.Status);
            Assert.Equal(7, target.FiscalYear.Id);
            Assert.Equal("2026-01-01", target.AnalysisFrom);
            Assert.Equal("2026-11-30", target.AnalysisTo);
            Assert.Equal("2026-12-17T10:00:00Z", target.ReadAt);
            Assert.Equal(5, target.LatestComputedRzis.Id);
            Assert.Equal("410", Assert.Single(target.Accounts).Number);
            Assert.Single(target.ComputedRzis);
            Assert.Single(target.TaxDeclarations);
            Assert.Single(target.Statements);
        }

        [Fact]
        public void CopyOutcome_CopiesFailedStatusAndError()
        {
            var source = new KzfClientResult { Nip = "1", DatabaseName = "Nexo_A" };
            KontrolaFinansowaLogic.MarkEmpty(source, KzfStatus.Failed, "Baza nie istnieje na serwerze albo nie jest dostępna.");
            var target = new KzfClientResult { Nip = "2", DatabaseName = "Nexo_A" };

            KontrolaFinansowaLogic.CopyOutcome(source, target);

            Assert.Equal("FAILED", target.Status);
            Assert.Equal(source.Error, target.Error);
            Assert.Empty(target.Accounts);
        }

        // ---- echo pol z zadania

        [Fact]
        public void Echo_KeepsShortValuesAndNullAndCutsLongOnes()
        {
            Assert.Null(KontrolaFinansowaLogic.Echo(null, 10));
            Assert.Equal("", KontrolaFinansowaLogic.Echo("", 10));
            Assert.Equal("1234567890", KontrolaFinansowaLogic.Echo("1234567890", 10));
            Assert.Equal("1234567890", KontrolaFinansowaLogic.Echo("12345678901234", 10));
        }

        [Fact]
        public void Echo_DoesNotSplitSurrogatePair()
        {
            string value = new string('a', 9) + "\U0001F600" + "zzz";      // para zastepcza zaczyna sie na indeksie 9

            string cut = KontrolaFinansowaLogic.Echo(value, 10);

            Assert.Equal(new string('a', 9), cut);
            Assert.False(char.IsHighSurrogate(cut[^1]));
        }

        [Fact]
        public void NewResult_TrimsEchoOfNipAndDatabaseNameAndHandlesNullClient()
        {
            var longNip = new KadryClientDatabase { Nip = new string('9', 5000), DatabaseName = "Nexo_" + new string('x', 5000) };

            var result = KontrolaFinansowaLogic.NewResult(longNip);

            Assert.Equal(KontrolaFinansowaLogic.MaxNipEchoLength, result.Nip.Length);
            Assert.Equal(KontrolaFinansowaLogic.MaxDatabaseNameEchoLength, result.DatabaseName.Length);
            Assert.StartsWith("Nexo_xxx", result.DatabaseName);

            var empty = KontrolaFinansowaLogic.NewResult(null);
            Assert.Null(empty.Nip);
            Assert.Null(empty.DatabaseName);
        }

        [Fact]
        public void NewResult_KeepsNormalValuesUntouched()
        {
            var result = KontrolaFinansowaLogic.NewResult(new KadryClientDatabase { Nip = "7791011327", DatabaseName = "Nexo_EMTRIBUTUM SP. Z O.O." });

            Assert.Equal("7791011327", result.Nip);
            Assert.Equal("Nexo_EMTRIBUTUM SP. Z O.O.", result.DatabaseName);
        }

        [Fact]
        public void EchoLimits_AreAboveTheLongestValidValues()
        {
            Assert.True(KontrolaFinansowaLogic.MaxDatabaseNameEchoLength > GratyfikantReadOnlyAccess.MaxDatabaseNameLength);
            Assert.True(KontrolaFinansowaLogic.MaxNipEchoLength >= 20);   // clients.nip to VARCHAR(20)
        }

        // ---- przerwanie odczytu: przekroczenia czasu, budzet czasu

        [Fact]
        public void ReadGuard_ThreeConsecutiveTimeoutsAbortTheRest()
        {
            var guard = new KontrolaFinansowaLogic.ReadGuard();

            guard.RecordFailure(timedOut: true);
            guard.RecordFailure(timedOut: true);
            Assert.False(guard.Aborted);
            guard.RecordFailure(timedOut: true);

            Assert.True(guard.Aborted);
            Assert.Equal(KontrolaFinansowaLogic.ConsecutiveTimeoutsText, guard.AbortReason);
        }

        [Fact]
        public void ReadGuard_SuccessOrOtherFailureResetsTheTimeoutCounter()
        {
            var guard = new KontrolaFinansowaLogic.ReadGuard();

            guard.RecordFailure(timedOut: true);
            guard.RecordFailure(timedOut: true);
            guard.RecordSuccess();
            guard.RecordFailure(timedOut: true);
            guard.RecordFailure(timedOut: true);
            guard.RecordFailure(timedOut: false);       // inny blad niz przekroczenie czasu tez zeruje
            guard.RecordFailure(timedOut: true);
            guard.RecordFailure(timedOut: true);

            Assert.False(guard.Aborted);
            Assert.Null(guard.AbortReason);
        }

        [Fact]
        public void ReadGuard_BudgetExceededAbortsAndKeepsFirstReason()
        {
            var guard = new KontrolaFinansowaLogic.ReadGuard();

            guard.AbortBudgetExceeded();
            guard.RecordFailure(timedOut: true);
            guard.RecordFailure(timedOut: true);
            guard.RecordFailure(timedOut: true);

            Assert.True(guard.Aborted);
            Assert.Equal(KontrolaFinansowaLogic.BudgetExceededText, guard.AbortReason);
        }

        [Fact]
        public void ReadGuard_ReasonTextsAreReadablePolishAndMatchTheConstants()
        {
            Assert.Contains($"{KontrolaFinansowaLogic.RequestBudgetMinutes} min", KontrolaFinansowaLogic.BudgetExceededText);
            Assert.Contains($"{KontrolaFinansowaLogic.MaxConsecutiveTimeouts} kolejnych", KontrolaFinansowaLogic.ConsecutiveTimeoutsText);
            Assert.Contains("Spróbuj ponownie", KontrolaFinansowaLogic.BudgetExceededText);
            Assert.Contains("Spróbuj ponownie", KontrolaFinansowaLogic.ConsecutiveTimeoutsText);
            Assert.Contains("Spróbuj ponownie", KontrolaFinansowaLogic.BusyText);
        }

        [Fact]
        public void RequestBudget_IsShorterThanTheClientReadTimeoutIncludingGateWait()
        {
            const int clientTimeoutSeconds = 600;     // nexo_kzm_client.read_declarations(timeout_seconds=600)

            Assert.True(KontrolaFinansowaLogic.RequestBudgetMinutes * 60 + KontrolaFinansowaLogic.GateWaitSeconds < clientTimeoutSeconds);
        }

        [Fact]
        public void IsTimeout_RecognisesTimeoutExceptionsAndNothingElse()
        {
            Assert.True(KontrolaFinansowaLogic.IsTimeout(new TimeoutException()));
            Assert.True(KontrolaFinansowaLogic.IsTimeout(new InvalidOperationException("x", new TimeoutException())));
            Assert.False(KontrolaFinansowaLogic.IsTimeout(new InvalidOperationException("x")));
            Assert.False(KontrolaFinansowaLogic.IsTimeout(new OperationCanceledException()));
            Assert.False(KontrolaFinansowaLogic.IsTimeout(null));
        }

        // ---- NULL w kolumnie funkcji skladnika

        [Fact]
        public void ToGuidOrEmpty_NullDbNullAndGarbageGiveEmptyGuidAndMapToOther()
        {
            Assert.Equal(Guid.Empty, KontrolaFinansowaLogic.ToGuidOrEmpty(null));
            Assert.Equal(Guid.Empty, KontrolaFinansowaLogic.ToGuidOrEmpty(DBNull.Value));
            Assert.Equal(Guid.Empty, KontrolaFinansowaLogic.ToGuidOrEmpty("nie guid"));
            Assert.Equal(Guid.Empty, KontrolaFinansowaLogic.ToGuidOrEmpty(5));
            Assert.Equal("OTHER", KontrolaFinansowaLogic.FunctionName(KontrolaFinansowaLogic.ToGuidOrEmpty(null)));
        }

        [Fact]
        public void ToGuidOrEmpty_KeepsGuidAndParsesText()
        {
            Assert.Equal(FnWn, KontrolaFinansowaLogic.ToGuidOrEmpty(FnWn));
            Assert.Equal(FnMa, KontrolaFinansowaLogic.ToGuidOrEmpty(FnMa.ToString()));
            Assert.Equal("SALDO_WN", KontrolaFinansowaLogic.FunctionName(KontrolaFinansowaLogic.ToGuidOrEmpty(FnWn)));
        }

        [Fact]
        public void BuildAccounts_AssignmentWithEmptyFunctionIsOtherNotAnError()
        {
            var turnovers = new[] { Turnover(1, "871", "Podatek", 7284m, 0m) };
            var components = new[] { Component(100035, 67049, "J", 1, "871", Guid.Empty) };

            var account = Assert.Single(KontrolaFinansowaLogic.BuildAccounts(turnovers, components));

            Assert.Equal("OTHER", account.Assignments[0].Function);
            Assert.Equal(Guid.Empty.ToString(), account.Assignments[0].FunctionId);
        }

        // ---- polaczenie bez puli

        [Fact]
        public void BuildConnectionString_NoPoolingReadOnlyIntentAndOwnApplicationName()
        {
            var builder = new SqlConnectionStringBuilder(KontrolaFinansowaSqlService.BuildConnectionString("srv\\INST", "reader", "pass-word", "Nexo_Firma"));

            Assert.False(builder.Pooling);
            Assert.Equal(ApplicationIntent.ReadOnly, builder.ApplicationIntent);
            Assert.Equal("Nexo_Firma", builder.InitialCatalog);
            Assert.Equal("reader", builder.UserID);
            Assert.Equal("NexoBridge-KontrolaFinansowa", builder.ApplicationName);
        }

        // ---- limity zadania

        [Fact]
        public void RequestLimits_AreSensible()
        {
            Assert.Equal(256 * 1024, KontrolaFinansowaLogic.MaxRequestBodyBytes);
            Assert.True(KontrolaFinansowaLogic.MaxRequestBodyBytes > KontrolaFinansowaLogic.MaxClientDatabases * 300);   // 400 pozycji z zapasem
            Assert.Equal(3, KontrolaFinansowaLogic.MaxConsecutiveTimeouts);
        }

        [Theory]
        [InlineData("Nexo_Firma", true)]
        [InlineData("nexo_firma", true)]
        [InlineData("master", false)]
        [InlineData("tempdb", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        [InlineData("Nexo_a\u0001b", false)]
        public void IsValidDatabaseName_AcceptsOnlyNexoDatabases(string name, bool expected)
        {
            Assert.Equal(expected, KontrolaFinansowaSqlService.IsValidDatabaseName(name));
        }

        // ---- mapowanie funkcji skladnikow i pozycja zysku netto

        [Fact]
        public void FunctionName_MapsKnownFunctionsAndLeavesRestAsOther()
        {
            Assert.Equal("SALDO_WN", KontrolaFinansowaLogic.FunctionName(FnWn));
            Assert.Equal("SALDO_MA", KontrolaFinansowaLogic.FunctionName(FnMa));
            Assert.Equal("OTHER", KontrolaFinansowaLogic.FunctionName(FnOther));
            Assert.Equal("OTHER", KontrolaFinansowaLogic.FunctionName(Guid.Empty));
        }

        [Fact]
        public void StatementKind_Type2IsRzisOtherwiseCit()
        {
            Assert.Equal("RZIS", KontrolaFinansowaLogic.StatementKind(2));
            Assert.Equal("CIT", KontrolaFinansowaLogic.StatementKind(3));
        }

        [Theory]
        [InlineData("Zysk (strata) netto (I-J-K)", true)]
        [InlineData("Zysk (strata) netto (L-M-N)", true)]
        [InlineData("Zysk (strata) netto (J-K)", true)]
        [InlineData("Zysk/strata netto (A-B+C-D-E)", true)]
        [InlineData("  zysk/ strata netto (A-B+C-D-E)  ", true)]
        [InlineData("Zysk/strata netto (A-B+C-D-E) (dla jednostek mikro, o których mowa w art. 3 ust. 1a pkt 1, 3 i 4 oraz ust. 1b ustawy)", true)]
        [InlineData("Zysk (strata) brutto (H+I-J+K-L)", false)]
        [InlineData("Zysk (strata) z działalności operacyjnej (C+D-E)", false)]
        [InlineData("Przychody netto ze sprzedaży i zrównane z nimi, w tym:", false)]
        [InlineData("Podatek dochodowy", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IsNetProfitName_RecognisesStandardAndMicroVariants(string name, bool expected)
        {
            Assert.Equal(expected, KontrolaFinansowaLogic.IsNetProfitName(name));
        }

        [Theory]
        [InlineData("Rachunek zysków i strat (wariant porównawczy) standardowy", "J", "Podatek")]
        [InlineData("Rachunek zysków i strat (wariant porównawczy) dla małych jednostek", "I", "Podatek")]
        [InlineData("Rachunek zysków i strat (wariant kalkulacyjny) standardowy", "M", "Podatek")]
        [InlineData("Rachunek zysków i strat dla mikrojednostek", "E", "Podatek dochodowy")]
        public void BuildComputedRzis_KeepsExplicitTaxZeroApartFromOtherCharges(string definition, string code, string name)
        {
            var report = new KontrolaFinansowaLogic.ComputedRow { Id = 1, DefinitionName = definition };
            var tax = new KontrolaFinansowaLogic.ValueRow
                { ReportId = 1, FieldId = 10, Symbol = code, Code = code, Name = name, Value = 0m };
            var other = new KontrolaFinansowaLogic.ValueRow
                { ReportId = 1, FieldId = 11, Symbol = "K", Code = "K", Name = "Pozostałe obowiązkowe zmniejszenia", Value = 7284m };
            var result = Assert.Single(KontrolaFinansowaLogic.BuildComputedRzis(
                new[] { report }, new[] { tax, other }, Array.Empty<KontrolaFinansowaLogic.ComponentRow>()));

            Assert.Equal(10, result.IncomeTaxPosition.FieldId);
            Assert.Equal(code, result.IncomeTaxPosition.Symbol);
            Assert.Equal(0m, result.IncomeTaxPosition.Value);
            Assert.Equal(7284m, Assert.Single(result.Positions).Value);
        }

        [Fact]
        public void BuildComputedRzis_IncomeTaxMissingValueOrAmbiguousFieldDoesNotBecomeZero()
        {
            var report = new KontrolaFinansowaLogic.ComputedRow { Id = 1, DefinitionName = "Własny wariant" };
            var tax = new KontrolaFinansowaLogic.ValueRow { ReportId = 1, FieldId = 10, Name = "Podatek dochodowy" };
            var components = Array.Empty<KontrolaFinansowaLogic.ComponentRow>();
            Assert.Null(Assert.Single(KontrolaFinansowaLogic.BuildComputedRzis(
                new[] { report }, new[] { tax }, components)).IncomeTaxPosition);

            tax.Value = 2m;
            var duplicate = new KontrolaFinansowaLogic.ValueRow
                { ReportId = 1, FieldId = 11, Name = "Podatek dochodowy", Value = 4m };
            Assert.Null(Assert.Single(KontrolaFinansowaLogic.BuildComputedRzis(
                new[] { report }, new[] { tax, duplicate }, components)).IncomeTaxPosition);
        }

        [Fact]
        public void LastDayOfMonth_HandlesFebruaryAndYearEnd()
        {
            Assert.Equal(new DateTime(2026, 2, 28), KontrolaFinansowaLogic.LastDayOfMonth(2026, 2));
            Assert.Equal(new DateTime(2028, 2, 29), KontrolaFinansowaLogic.LastDayOfMonth(2028, 2));
            Assert.Equal(new DateTime(2026, 12, 31), KontrolaFinansowaLogic.LastDayOfMonth(2026, 12));
            Assert.Equal(new DateTime(2026, 11, 30), KontrolaFinansowaLogic.LastDayOfMonth(2026, 11));
        }

        // ---- skladanie kont z podpieciami

        private static KontrolaFinansowaLogic.TurnoverRow Turnover(int id, string number, string name, decimal wn, decimal ma, decimal wnMonth = 0m, decimal maMonth = 0m) => new()
        {
            Id = id, Number = number, Name = name, DebitYtd = wn, CreditYtd = ma, DebitMonth = wnMonth, CreditMonth = maMonth,
        };

        private static KontrolaFinansowaLogic.ComponentRow Component(int instance, int field, string symbol, int accountId, string accountNumber, Guid fn, bool plus = true) => new()
        {
            InstanceId = instance, FieldId = field, FieldSymbol = symbol, FieldName = "Pozycja " + symbol, AccountId = accountId, AccountNumber = accountNumber, Function = fn, Plus = plus,
        };

        [Fact]
        public void BuildAccounts_AttachesAssignmentsFromAllInstancesIncludingAnalytics()
        {
            var turnovers = new[]
            {
                Turnover(1, "410", "Koszty NKUP", 53399.00m, 0m, 4120.50m, 0m),
                Turnover(2, "703", "Sprzedaz uslug", 0m, 1456471.29m, 0m, 147461.00m),
            };
            var components = new[]
            {
                Component(100035, 67016, "B_VII", 1, "410", FnWn),
                Component(100036, 70005, "B_VII", 1, "410-01", FnWn),        // analityka tego syntetyka
                Component(100035, 67001, "A", 2, "703", FnMa),
                Component(100034, 99999, "X", 77, "999", FnWn),             // konto bez obrotow - nie trafia do wyniku
            };

            var accounts = KontrolaFinansowaLogic.BuildAccounts(turnovers, components);

            Assert.Equal(new[] { "410", "703" }, accounts.Select(a => a.Number).ToArray());
            var a410 = accounts[0];
            Assert.Equal(53399.00m, a410.DebitYtd);
            Assert.Equal(0m, a410.CreditYtd);
            Assert.Equal(4120.50m, a410.DebitMonth);
            Assert.Equal(2, a410.Assignments.Count);
            Assert.Equal(new[] { 100035, 100036 }, a410.Assignments.Select(x => x.InstanceId).ToArray());
            Assert.Equal(new[] { "410", "410-01" }, a410.Assignments.Select(x => x.ComponentAccountNumber).ToArray());
            Assert.All(a410.Assignments, x => Assert.Equal("SALDO_WN", x.Function));
            Assert.Equal(FnWn.ToString(), a410.Assignments[0].FunctionId);
            var a703 = accounts[1];
            Assert.Single(a703.Assignments);
            Assert.Equal("SALDO_MA", a703.Assignments[0].Function);
            Assert.Equal(147461.00m, a703.CreditMonth);
        }

        [Fact]
        public void BuildAccounts_AccountWithoutComponentsHasEmptyAssignmentsAndOtherFunctionKeepsId()
        {
            var turnovers = new[] { Turnover(5, "490", "Wyniki", 0m, 80167.42m), Turnover(6, "871", "Podatek dochodowy", 7284m, 0m) };
            var components = new[] { Component(100036, 67050, "K", 6, "871", FnOther) };

            var accounts = KontrolaFinansowaLogic.BuildAccounts(turnovers, components);

            Assert.Empty(accounts[0].Assignments);
            Assert.Equal("OTHER", accounts[1].Assignments[0].Function);
            Assert.Equal(FnOther.ToString(), accounts[1].Assignments[0].FunctionId);
        }

        // ---- wyliczone RZiS

        private static KontrolaFinansowaLogic.ComputedRow Computed(int id, int? instance, string from, string to, string on) => new()
        {
            Id = id, DefinitionId = 6700, InstanceId = instance, DefinitionName = "RZiS porownawczy",
            From = DateTime.Parse(from), To = DateTime.Parse(to), ComputedOn = DateTime.Parse(on),
        };

        private static KontrolaFinansowaLogic.ValueRow Value(int report, int field, string symbol, string name, decimal? value) => new()
        {
            ReportId = report, FieldId = field, Symbol = symbol, Name = name, Value = value,
        };

        [Fact]
        public void BuildComputedRzis_PicksNetProfitAndKeepsNonZeroOrAssignedPositions()
        {
            var computed = new[] { Computed(100074, 100035, "2026-01-01", "2026-11-30", "2026-12-09") };
            var values = new[]
            {
                Value(100074, 67051, "L", "Zysk (strata) netto (I-J-K)", -36510.93m),
                Value(100074, 67049, "J", "Podatek dochodowy", 0m),                // zero, ale ma skladniki
                Value(100074, 67050, "K", "Pozostale obowiazkowe zmniejszenia zysku", 7284m),
                Value(100074, 67011, "B_IV", "Podatki i oplaty, w tym:", 0m),        // zero i bez skladnikow - pomijana
                Value(100074, 67012, "B_IV_1", "Pozycja bez wartosci", null),        // brak wartosci i skladnikow - pomijana
            };
            var components = new[] { Component(100035, 67049, "J", 1, "871", FnWn), Component(100099, 67011, "B_IV", 2, "400", FnWn) };

            var result = KontrolaFinansowaLogic.BuildComputedRzis(computed, values, components);

            var rzis = Assert.Single(result);
            Assert.Equal(-36510.93m, rzis.NetProfit);
            Assert.Equal("2026-01-01", rzis.PeriodFrom);
            Assert.Equal("2026-11-30", rzis.PeriodTo);
            Assert.Equal("2026-12-09", rzis.ComputedOn);
            Assert.Equal(new[] { 67049, 67050, 67051 }, rzis.Positions.Select(p => p.FieldId).ToArray());
            Assert.Equal(0m, rzis.Positions.Single(p => p.Symbol == "J").Value);
            Assert.Equal(7284m, rzis.Positions.Single(p => p.Symbol == "K").Value);
        }

        [Fact]
        public void BuildComputedRzis_MicroVariantNetProfitFromSlashName()
        {
            var computed = new[] { Computed(100014, 100036, "2026-01-01", "2026-05-31", "2026-06-11") };
            var values = new[]
            {
                Value(100014, 70001, "A", "Przychody podstawowej dzialalnosci operacyjnej i zrownane z nimi, w tym:", 10000m),
                Value(100014, 70013, "F", "Zysk/strata netto (A-B+C-D-E)", -91497.20m),
            };

            var rzis = Assert.Single(KontrolaFinansowaLogic.BuildComputedRzis(computed, values, Array.Empty<KontrolaFinansowaLogic.ComponentRow>()));

            Assert.Equal(-91497.20m, rzis.NetProfit);
        }

        [Fact]
        public void BuildComputedRzis_NoNetProfitPositionOrNoValueGivesNull()
        {
            var computed = new[]
            {
                Computed(1, 10, "2026-01-01", "2026-11-30", "2026-12-09"),
                Computed(2, 10, "2026-11-01", "2026-11-30", "2026-12-09"),
                Computed(3, null, "2026-10-01", "2026-10-31", "2026-12-09"),
            };
            var values = new[]
            {
                Value(1, 5, "A", "Przychody", 1m),                                        // brak pozycji zysku netto
                Value(2, 6, "L", "Zysk (strata) netto (I-J-K)", null),                    // pozycja jest, wartosci brak
            };

            var result = KontrolaFinansowaLogic.BuildComputedRzis(computed, values, Array.Empty<KontrolaFinansowaLogic.ComponentRow>());

            Assert.Equal(new[] { 1, 2, 3 }, result.Select(r => r.Id).ToArray());     // kolejnosc z wejscia (najnowsze pierwsze)
            Assert.All(result, r => Assert.Null(r.NetProfit));
            Assert.Single(result[0].Positions);
            Assert.Empty(result[1].Positions);
            Assert.Empty(result[2].Positions);
            Assert.Null(result[2].InstanceId);
        }

        [Fact]
        public void BuildLatestRzis_ReturnsNullForNoRowAndMapsFields()
        {
            Assert.Null(KontrolaFinansowaLogic.BuildLatestRzis(null));

            var latest = KontrolaFinansowaLogic.BuildLatestRzis(Computed(100075, 100035, "2026-11-01", "2026-11-30", "2026-12-09"));

            Assert.Equal(100075, latest.Id);
            Assert.Equal(6700, latest.DefinitionId);
            Assert.Equal(100035, latest.InstanceId);
            Assert.Equal("2026-11-01", latest.PeriodFrom);
            Assert.Equal("2026-12-09", latest.ComputedOn);
        }

        // ---- budowa odpowiedzi i JSON

        [Fact]
        public void MarkEmpty_ClearsDataKeepsIdentityAndSetsStatus()
        {
            var item = new KzfClientResult
            {
                Nip = "123", DatabaseName = "Nexo_Firma", Status = KzfStatus.Ok, FiscalYear = new KzfFiscalYear { Id = 1 },
                AnalysisFrom = "2026-01-01", AnalysisTo = "2026-11-30", ReadAt = "2026-12-17T10:00:00Z",
                Accounts = { new KzfAccount { Number = "410" } },
                ComputedRzis = { new KzfComputedRzis { Id = 1 } },
                TaxDeclarations = { new KzfTaxDeclaration { Id = 2 } },
                Statements = { new KzfStatement { InstanceId = 3 } },
                LatestComputedRzis = new KzfLatestRzis { Id = 4 },
            };

            KontrolaFinansowaLogic.MarkEmpty(item, KzfStatus.NotApplicable, KontrolaFinansowaLogic.NotApplicableNoFiscalYear);

            Assert.Equal("NOT_APPLICABLE", item.Status);
            Assert.Equal(KontrolaFinansowaLogic.NotApplicableNoFiscalYear, item.Error);
            Assert.Null(item.FiscalYear);
            Assert.Null(item.AnalysisFrom);
            Assert.Null(item.AnalysisTo);
            Assert.Null(item.LatestComputedRzis);
            Assert.Empty(item.Accounts);
            Assert.Empty(item.ComputedRzis);
            Assert.Empty(item.TaxDeclarations);
            Assert.Empty(item.Statements);
            Assert.Equal("123", item.Nip);
            Assert.Equal("Nexo_Firma", item.DatabaseName);
            Assert.Equal("2026-12-17T10:00:00Z", item.ReadAt);
        }

        [Fact]
        public void UtcText_FormatsContractTimestamp()
        {
            Assert.Equal("2026-12-17T10:00:00Z", KontrolaFinansowaLogic.UtcText(new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc)));
        }

        [Theory]
        [InlineData(2026, 7, 17, 10, 0, 0)]     // lato (czas letni w strefie serwera)
        [InlineData(2026, 12, 17, 10, 5, 9)]    // zima
        public void UtcText_ConvertsLocalTimeToUtc(int year, int month, int day, int hour, int minute, int second)
        {
            var utc = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc);

            string fromLocal = KontrolaFinansowaLogic.UtcText(utc.ToLocalTime());

            Assert.Equal(KontrolaFinansowaLogic.UtcText(utc), fromLocal);
            Assert.Equal($"{year:0000}-{month:00}-{day:00}T{hour:00}:{minute:00}:{second:00}Z", fromLocal);
        }

        [Fact]
        public void UtcText_UtcKindStaysUnchangedAndUnspecifiedIsTreatedAsServerLocalTime()
        {
            var utc = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
            var unspecified = DateTime.SpecifyKind(utc.ToLocalTime(), DateTimeKind.Unspecified);

            Assert.Equal("2026-12-17T10:00:00Z", KontrolaFinansowaLogic.UtcText(utc));
            Assert.Equal("2026-12-17T10:00:00Z", KontrolaFinansowaLogic.UtcText(unspecified));
        }

        [Fact]
        public void Response_SerializesCamelCaseContract()
        {
            var response = new KzfReadResponse { PeriodYear = 2026, PeriodMonth = 11 };
            var ok = new KzfClientResult
            {
                Nip = "1234567890",
                DatabaseName = "Nexo_Firma ŻÓŁĆ",
                Status = KzfStatus.Ok,
                FiscalYear = new KzfFiscalYear { Id = 100003, From = "2026-01-01", To = "2026-12-31" },
                AnalysisFrom = "2026-01-01",
                AnalysisTo = "2026-11-30",
                ReadAt = "2026-12-17T10:00:00Z",
            };
            ok.Statements.Add(new KzfStatement { InstanceId = 100035, DefinitionId = 6700, Name = "RZiS", Kind = "RZIS" });
            ok.ComputedRzis.Add(new KzfComputedRzis
            {
                Id = 100074, DefinitionId = 6700, InstanceId = 100035, DefinitionName = "RZiS", PeriodFrom = "2026-01-01", PeriodTo = "2026-11-30",
                ComputedOn = "2026-12-09", NetProfit = -36510.93m,
                Positions = { new KzfPosition { FieldId = 67049, Symbol = "J", Name = "Podatek dochodowy", Value = 0.00m } },
            });
            ok.LatestComputedRzis = new KzfLatestRzis { Id = 100075, DefinitionId = 6700, InstanceId = 100035, PeriodFrom = "2026-11-01", PeriodTo = "2026-11-30", ComputedOn = "2026-12-09" };
            ok.Accounts.Add(new KzfAccount
            {
                Id = 100819, Number = "410", Name = "Koszty NKUP", DebitYtd = 53399.00m, CreditYtd = 0m, DebitMonth = 4120.50m, CreditMonth = 0m,
                Assignments =
                {
                    new KzfAssignment
                    {
                        InstanceId = 100035, FieldId = 67016, FieldSymbol = "B_VII", FieldName = "Pozostale koszty rodzajowe", Function = "SALDO_WN",
                        FunctionId = FnWn.ToString(), Plus = true, ComponentAccountNumber = "410",
                    },
                },
            });
            ok.TaxDeclarations.Add(new KzfTaxDeclaration
            {
                Id = 101211, Name = "Zaliczka miesięczna CIT", PeriodFrom = "2026-04-01", PeriodTo = "2026-04-30", IsDraft = false, IsCorrection = true, Amount = 5402.00m,
            });
            var failed = new KzfClientResult { DatabaseName = "Nexo_Zla" };
            KontrolaFinansowaLogic.MarkEmpty(failed, KzfStatus.Failed, "Baza nie istnieje na serwerze albo nie jest dostępna.");
            response.Items.Add(ok);
            response.Items.Add(failed);

            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(response));
            var root = doc.RootElement;
            var item = root.GetProperty("items")[0];

            Assert.Equal(2026, root.GetProperty("periodYear").GetInt32());
            Assert.Equal(11, root.GetProperty("periodMonth").GetInt32());
            Assert.Equal("OK", item.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("error").ValueKind);
            Assert.Equal("Nexo_Firma ŻÓŁĆ", item.GetProperty("databaseName").GetString());
            Assert.Equal(100003, item.GetProperty("fiscalYear").GetProperty("id").GetInt32());
            Assert.Equal("2026-01-01", item.GetProperty("fiscalYear").GetProperty("from").GetString());
            Assert.Equal("2026-11-30", item.GetProperty("analysisTo").GetString());
            Assert.Equal("RZIS", item.GetProperty("statements")[0].GetProperty("kind").GetString());
            var rzis = item.GetProperty("computedRzis")[0];
            Assert.Equal(-36510.93m, rzis.GetProperty("netProfit").GetDecimal());
            Assert.Equal(67049, rzis.GetProperty("positions")[0].GetProperty("fieldId").GetInt32());
            Assert.Equal("J", rzis.GetProperty("positions")[0].GetProperty("symbol").GetString());
            Assert.Equal(100075, item.GetProperty("latestComputedRzis").GetProperty("id").GetInt32());
            var account = item.GetProperty("accounts")[0];
            Assert.Equal(53399.00m, account.GetProperty("debitYtd").GetDecimal());
            Assert.Equal(4120.50m, account.GetProperty("debitMonth").GetDecimal());
            var assignment = account.GetProperty("assignments")[0];
            Assert.Equal("SALDO_WN", assignment.GetProperty("function").GetString());
            Assert.Equal(FnWn.ToString(), assignment.GetProperty("functionId").GetString());
            Assert.True(assignment.GetProperty("plus").GetBoolean());
            Assert.Equal("410", assignment.GetProperty("componentAccountNumber").GetString());
            var declaration = item.GetProperty("taxDeclarations")[0];
            Assert.Equal(5402.00m, declaration.GetProperty("amount").GetDecimal());
            Assert.True(declaration.GetProperty("isCorrection").GetBoolean());
            Assert.False(declaration.GetProperty("isDraft").GetBoolean());
            Assert.Equal("2026-12-17T10:00:00Z", item.GetProperty("readAt").GetString());

            var bad = root.GetProperty("items")[1];
            Assert.Equal("FAILED", bad.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, bad.GetProperty("fiscalYear").ValueKind);
            Assert.Equal(JsonValueKind.Null, bad.GetProperty("latestComputedRzis").ValueKind);
            Assert.Equal(0, bad.GetProperty("accounts").GetArrayLength());
            Assert.Equal(0, bad.GetProperty("taxDeclarations").GetArrayLength());
        }

        [Fact]
        public void Response_NetProfitNullSerializesAsNull()
        {
            var rzis = new KzfComputedRzis { Id = 1, NetProfit = null };

            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(rzis));

            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("netProfit").ValueKind);
        }

        // ---- straznik SQL (tylko SELECT)

        [Fact]
        public void AllServiceQueriesPassReadOnlyGuard()
        {
            Assert.NotEmpty(KontrolaFinansowaSqlService.AllQueries);
            Assert.All(KontrolaFinansowaSqlService.AllQueries, sql => Assert.True(KontrolaFinansowaLogic.IsReadOnlySelect(sql), sql));
        }

        [Fact]
        public void AllServiceQueriesReadOnlyTheModelSchemaWithoutCommentsOrSystemProcedures()
        {
            Assert.All(KontrolaFinansowaSqlService.AllQueries, sql =>
            {
                Assert.Contains("ModelDanychContainer.", sql);
                Assert.DoesNotContain("--", sql);
                Assert.DoesNotContain("/*", sql);
                Assert.DoesNotContain("xp_", sql, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("sp_", sql, StringComparison.OrdinalIgnoreCase);
            });
        }

        [Fact]
        public void ValuesSql_BuildsOnlyIntegerIdList()
        {
            string sql = KontrolaFinansowaSqlService.ValuesSql(new[] { 100074, 100075, 100074 });

            Assert.Contains("IN (100074,100075)", sql);
            Assert.True(KontrolaFinansowaLogic.IsReadOnlySelect(sql));
            Assert.Contains("IN (0)", KontrolaFinansowaSqlService.ValuesSql(Array.Empty<int>()));
        }

        [Theory]
        [InlineData("INSERT INTO ModelDanychContainer.Deklaracje VALUES (1)")]
        [InlineData("UPDATE ModelDanychContainer.Deklaracje SET Nazwa = N'x'")]
        [InlineData("DELETE FROM ModelDanychContainer.Deklaracje")]
        [InlineData("EXEC sp_who")]
        [InlineData("SELECT 1; DROP TABLE x")]
        [InlineData("SELECT * INTO #t FROM ModelDanychContainer.Deklaracje")]
        [InlineData("MERGE ModelDanychContainer.Deklaracje USING x ON 1=1 WHEN MATCHED THEN DELETE")]
        [InlineData("ALTER TABLE x ADD y int")]
        [InlineData("WITH x AS (SELECT 1) UPDATE y SET a = 1")]
        [InlineData("")]
        [InlineData(null)]
        public void IsReadOnlySelect_RejectsWritesAndMultiStatements(string sql)
        {
            Assert.False(KontrolaFinansowaLogic.IsReadOnlySelect(sql));
        }

        [Theory]
        [InlineData("SELECT 1")]
        [InlineData("  select name from sys.databases where name = @n")]
        public void IsReadOnlySelect_AcceptsPlainSelect(string sql)
        {
            Assert.True(KontrolaFinansowaLogic.IsReadOnlySelect(sql));
        }
    }
}
