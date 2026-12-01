using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using NexoBridge.Models;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Logika kroku "Deklaracje ZUS i zaliczka PIT" bez Sfery: rozpoznanie istniejących deklaracji i zaliczki, wynagrodzenie płatnika,
    // składanie wyniku (prawdziwe dane z WARSZTATOWNI: luty, czerwiec, listopad 2026), niezatwierdzone listy, magazyn wyników.
    public class KadryDeklaracjeTests
    {
        private static readonly DateTime November = new DateTime(2026, 11, 1);

        private static KadryDeklaracjeZus Zus(string status, decimal social, decimal health, decimal funds, int rca, int rsa, string payer = "WARSZTATOWNIA", string error = null)
            => KadryDeklaracjeLogic.ZusItem(status, payer, social, health, funds, rca, rsa, error);

        private static KadryDeklaracjeOutcome Outcome(KadryDeklaracjeAdvance advance, params KadryDeklaracjeZus[] zus)
            => new KadryDeklaracjeOutcome { Declarations = zus.ToList(), Advance = advance, ListsCount = 2 };

        // ---- istniejące deklaracje ----

        [Fact]
        public void IsSettlementKind_OnlyKindOne()
        {
            Assert.True(KadryDeklaracjeLogic.IsSettlementKind(1));
            Assert.False(KadryDeklaracjeLogic.IsSettlementKind(2));
            Assert.False(KadryDeklaracjeLogic.IsSettlementKind(null));
        }

        [Theory]
        [InlineData("Zaliczka miesięczna od wypłat (3)", "2026-11-01", true)]
        [InlineData("zaliczka MIESIĘCZNA od wypłat", "2026-11-30", true)]
        [InlineData("Zaliczka miesięczna od wypłat (3)", "2026-10-31", false)]   // okres z innego miesiąca
        [InlineData("Zaliczka miesięczna od wypłat (3)", "2026-12-01", false)]
        [InlineData("Zaliczka kwartalna PIT", "2026-11-01", false)]               // inna deklaracja
        [InlineData("", "2026-11-01", false)]
        [InlineData(null, "2026-11-01", false)]
        public void IsAdvanceForMonth_MatchesNameAndPeriodStart(string name, string start, bool expected)
        {
            Assert.Equal(expected, KadryDeklaracjeLogic.IsAdvanceForMonth(name, DateTime.Parse(start), November));
        }

        [Fact]
        public void IsAdvanceForMonth_NoPeriod_IsNotExisting()
        {
            Assert.False(KadryDeklaracjeLogic.IsAdvanceForMonth("Zaliczka miesięczna od wypłat", null, November));
        }

        [Fact]
        public void IsAdvanceTemplateName_PrefixOnly()
        {
            Assert.True(KadryDeklaracjeLogic.IsAdvanceTemplateName("Zaliczka miesięczna od wypłat (12)"));
            Assert.False(KadryDeklaracjeLogic.IsAdvanceTemplateName("Zaliczka miesięczna liniowa PIT"));
            Assert.False(KadryDeklaracjeLogic.IsAdvanceTemplateName(null));
        }

        // ---- wynagrodzenie płatnika ----

        [Fact]
        public void PayerFee_RealNovemberData_Is18()
        {
            Assert.Equal(18.00m, KadryDeklaracjeLogic.PayerFee(5966.00m, 5948.00m));

            KadryDeklaracjeAdvance advance = KadryDeklaracjeLogic.PresentAdvance(KadryDeklaracjeItemStatus.Created, "Zaliczka miesięczna od wypłat (3)", 5948.00m, 5966.00m);
            Assert.Equal(5948.00m, advance.AmountToPay);
            Assert.Equal(5966.00m, advance.WithheldFromLists);
            Assert.Equal(18.00m, advance.PayerFee);
        }

        // ---- składanie wyniku: prawdziwe dane ----

        [Fact]
        public void BuildResult_RealFebruary_ZusCreatedAdvanceNoPayouts_IsCreated()
        {
            KadryDeklaracjeOutcome outcome = Outcome(KadryDeklaracjeLogic.NoPayoutsAdvance(), Zus(KadryDeklaracjeItemStatus.Created, 1788.29m, 432.54m, 144.12m, 0, 0));
            outcome.ListsCount = 0;

            KadryDeklaracjeResult result = KadryDeklaracjeLogic.BuildResult(outcome, null);

            Assert.Equal(KadryDeklaracjeStatus.Created, result.Status);
            KadryDeklaracjeZus dra = Assert.Single(result.Declarations);
            Assert.Equal(1788.29m, dra.Social);
            Assert.Equal(432.54m, dra.Health);
            Assert.Equal(144.12m, dra.LaborFunds);
            Assert.Equal(0, dra.RcaCount);
            Assert.Equal(0, dra.RsaCount);
            Assert.Equal(KadryDeklaracjeItemStatus.NoPayouts, result.Advance.Status);
            Assert.Equal(1, result.CreatedCount);
            Assert.Equal(0, result.FailedCount);
        }

        [Fact]
        public void BuildResult_RealJune_CountsRcaAndRsa()
        {
            KadryDeklaracjeOutcome outcome = Outcome(
                KadryDeklaracjeLogic.PresentAdvance(KadryDeklaracjeItemStatus.Created, "Zaliczka", 100m, 100m),
                Zus(KadryDeklaracjeItemStatus.Created, 1898.40m, 515.73m, 153.00m, 1, 1));

            KadryDeklaracjeResult result = KadryDeklaracjeLogic.BuildResult(outcome, null);

            KadryDeklaracjeZus dra = Assert.Single(result.Declarations);
            Assert.Equal((1898.40m, 515.73m, 153.00m), (dra.Social, dra.Health, dra.LaborFunds));
            Assert.Equal((1, 1), (dra.RcaCount, dra.RsaCount));
            Assert.Equal(2, result.CreatedCount);
        }

        [Fact]
        public void BuildResult_RealNovember_BothCreated_AdvanceWithPayerFee()
        {
            KadryDeklaracjeOutcome outcome = Outcome(
                KadryDeklaracjeLogic.PresentAdvance(KadryDeklaracjeItemStatus.Created, "Zaliczka miesięczna od wypłat (3)", 5948.00m, 5966.00m),
                Zus(KadryDeklaracjeItemStatus.Created, 19300.40m, 4737.32m, 1555.50m, 1, 0));

            KadryDeklaracjeResult result = KadryDeklaracjeLogic.BuildResult(outcome, null);

            Assert.Equal(KadryDeklaracjeStatus.Created, result.Status);
            Assert.Equal(19300.40m, result.Declarations[0].Social);
            Assert.Equal(18.00m, result.Advance.PayerFee);
            Assert.Equal(2, result.CreatedCount);
        }

        // ---- statusy ----

        [Fact]
        public void BuildResult_UnapprovedLists_IsInformationalAndCreatesNothing()
        {
            var outcome = new KadryDeklaracjeOutcome { ListsCount = 3, UnapprovedListsCount = 1 };

            KadryDeklaracjeResult result = KadryDeklaracjeLogic.BuildResult(outcome, null);

            Assert.Equal(KadryDeklaracjeStatus.UnapprovedLists, result.Status);
            Assert.Null(result.ErrorCode);
            Assert.Contains("Gratyfikancie", result.Message);
            Assert.Equal(3, result.ListsCount);
            Assert.Equal(1, result.UnapprovedListsCount);
            Assert.Empty(result.Declarations);
            Assert.Null(result.Advance);
            Assert.Equal(0, result.CreatedCount);
        }

        [Fact]
        public void BuildResult_EverythingExists_IsNothingToDo()
        {
            KadryDeklaracjeOutcome outcome = Outcome(
                KadryDeklaracjeLogic.PresentAdvance(KadryDeklaracjeItemStatus.Skipped, "Zaliczka", 10m, 10m),
                Zus(KadryDeklaracjeItemStatus.Skipped, 1m, 1m, 1m, 0, 0));

            KadryDeklaracjeResult result = KadryDeklaracjeLogic.BuildResult(outcome, null);

            Assert.Equal(KadryDeklaracjeStatus.NothingToDo, result.Status);
            Assert.Equal(2, result.SkippedCount);
            Assert.Equal(KadryDeklaracjeLogic.NothingToDoMessage, result.Message);
        }

        [Fact]
        public void BuildResult_NoDeclarationsToCreate_NoPayouts_IsNothingToDo_WithFlag()
        {
            var outcome = new KadryDeklaracjeOutcome { ZusNothingToCreate = true, Advance = KadryDeklaracjeLogic.NoPayoutsAdvance() };

            KadryDeklaracjeResult result = KadryDeklaracjeLogic.BuildResult(outcome, null);

            Assert.Equal(KadryDeklaracjeStatus.NothingToDo, result.Status);
            Assert.True(result.ZusNothingToCreate);
        }

        [Fact]
        public void BuildResult_ZusFailedAdvanceCreated_IsPartial()
        {
            KadryDeklaracjeOutcome outcome = Outcome(
                KadryDeklaracjeLogic.PresentAdvance(KadryDeklaracjeItemStatus.Created, "Zaliczka", 10m, 10m),
                Zus(KadryDeklaracjeItemStatus.Failed, 0m, 0m, 0m, 0, 0, error: "Brak numeru NIP płatnika"));

            KadryDeklaracjeResult result = KadryDeklaracjeLogic.BuildResult(outcome, null);

            Assert.Equal(KadryDeklaracjeStatus.Partial, result.Status);
            Assert.Equal(1, result.CreatedCount);
            Assert.Equal(1, result.FailedCount);
        }

        [Fact]
        public void BuildResult_AllFailed_IsFailedWithCalculationCode()
        {
            KadryDeklaracjeOutcome outcome = Outcome(
                KadryDeklaracjeLogic.FailedAdvance("Brak wzorca"),
                Zus(KadryDeklaracjeItemStatus.Failed, 0m, 0m, 0m, 0, 0, error: "x"));

            KadryDeklaracjeResult result = KadryDeklaracjeLogic.BuildResult(outcome, null);

            Assert.Equal(KadryDeklaracjeStatus.Failed, result.Status);
            Assert.Equal(KadryDeklaracjeErrorCode.CalculationFailed, result.ErrorCode);
            Assert.Equal(2, result.FailedCount);
        }

        [Fact]
        public void BuildResult_ZusEngineError_CountsAsFailure_AndAdvanceStillReported()
        {
            var outcome = new KadryDeklaracjeOutcome
            {
                ZusError = "Błąd odczytu deklaracji",
                Advance = KadryDeklaracjeLogic.PresentAdvance(KadryDeklaracjeItemStatus.Created, "Zaliczka", 10m, 10m),
            };

            KadryDeklaracjeResult result = KadryDeklaracjeLogic.BuildResult(outcome, null);

            Assert.Equal(KadryDeklaracjeStatus.Partial, result.Status);
            Assert.Equal("Błąd odczytu deklaracji", result.ZusError);
        }

        [Fact]
        public void BuildResult_GeneralError_TakesPrecedence()
        {
            var outcome = new KadryDeklaracjeOutcome { ErrorCode = KadryDeklaracjeErrorCode.LoginFailed, ErrorMessage = "Nie udało się zalogować" };

            KadryDeklaracjeResult result = KadryDeklaracjeLogic.BuildResult(outcome, null);

            Assert.Equal(KadryDeklaracjeStatus.Failed, result.Status);
            Assert.Equal(KadryDeklaracjeErrorCode.LoginFailed, result.ErrorCode);
            Assert.Equal("Nie udało się zalogować", result.Message);
        }

        [Fact]
        public void BuildResult_ManyWarnings_AreCappedTruncatedAndDeduplicated()
        {
            var warnings = Enumerable.Range(0, 40).Select(i => "ostrzeżenie " + i).Concat(new[] { "ostrzeżenie 1", "  ", new string('x', 900) });

            KadryDeklaracjeResult result = KadryDeklaracjeLogic.BuildResult(new KadryDeklaracjeOutcome(), warnings);

            Assert.Equal(KadryDeklaracjeLogic.MaxWarnings, result.Warnings.Count);
            Assert.Equal(result.Warnings.Count, result.Warnings.Distinct().Count());
            Assert.All(result.Warnings, w => Assert.True(w.Length <= KadryDeklaracjeLogic.MaxMessageLength + 1));
        }

        [Fact]
        public void FormatErrors_JoinsTextsAndIDataErrorInfo_Distinct()
        {
            var errors = new object[] { "Brak adresu", new TestError("Brak adresu", "Nieprawidłowy NIP"), null };

            Assert.Equal("Brak adresu; Nieprawidłowy NIP", KadryDeklaracjeLogic.FormatErrors(errors));
            Assert.Equal(string.Empty, KadryDeklaracjeLogic.FormatErrors(null));
        }

        private sealed class TestError : IDataErrorInfo
        {
            private readonly string _text;
            public TestError(string text, string error) { _text = text; Error = error; }
            public string Error { get; }
            public string this[string columnName] => null;
            public override string ToString() => _text;
        }

        // ---- Przelicz() rzuca wyjątek: deklaracja nie jest zapisywana, zaliczka idzie dalej ----

        [Fact]
        public void RecalcFailedItem_IsFailedWithNexoMessage_AndNoAmounts()
        {
            KadryDeklaracjeZus item = KadryDeklaracjeLogic.RecalcFailedItem("WARSZTATOWNIA", "Brak podstaw składek");

            Assert.Equal(KadryDeklaracjeItemStatus.Failed, item.Status);
            Assert.Contains("Brak podstaw składek", item.Error);
            Assert.Contains("nie zapisano", item.Error);
            Assert.Equal((0m, 0m, 0m, 0, 0), (item.Social, item.Health, item.LaborFunds, item.RcaCount, item.RsaCount));
            Assert.Contains("brak opisu błędu", KadryDeklaracjeLogic.RecalcFailedItem("X", null).Error);
        }

        [Fact]
        public void BuildResult_RecalcFailedZusAndCreatedAdvance_IsPartial()
        {
            KadryDeklaracjeOutcome outcome = Outcome(
                KadryDeklaracjeLogic.PresentAdvance(KadryDeklaracjeItemStatus.Created, "Zaliczka", 5948m, 5966m),
                KadryDeklaracjeLogic.RecalcFailedItem("WARSZTATOWNIA", "błąd Nexo"));

            KadryDeklaracjeResult result = KadryDeklaracjeLogic.BuildResult(outcome, null);

            Assert.Equal(KadryDeklaracjeStatus.Partial, result.Status);
            Assert.Equal(1, result.CreatedCount);
            Assert.Equal(1, result.FailedCount);
            Assert.Contains("błąd Nexo", result.Declarations[0].Error);
        }

        // ---- decyzja „czy wolno tworzyć” ----

        [Theory]
        [InlineData(3, 1, true)]
        [InlineData(1, 1, true)]
        [InlineData(3, 0, false)]
        [InlineData(0, 0, false)]   // brak list za miesiąc (np. tylko ZUS właścicielki) - wolno
        public void TryBlockForUnapprovedLists_BlocksOnlyWhenSomeListIsUnapproved(int lists, int unapproved, bool blocked)
        {
            var stats = new KadryDeklaracjeListStats { ListsCount = lists, UnapprovedCount = unapproved, PaymentsCount = 5, WithheldTax = 100m };

            Assert.Equal(blocked, KadryDeklaracjeLogic.TryBlockForUnapprovedLists(stats, out KadryDeklaracjeOutcome outcome));
            Assert.Equal(blocked, outcome != null);
        }

        [Fact]
        public void TryBlockForUnapprovedLists_BlockedOutcome_HasNothingCreatedAndInformationalStatus()
        {
            var stats = new KadryDeklaracjeListStats { ListsCount = 4, UnapprovedCount = 2 };
            KadryDeklaracjeLogic.TryBlockForUnapprovedLists(stats, out KadryDeklaracjeOutcome blocked);

            KadryDeklaracjeResult result = KadryDeklaracjeLogic.BuildResult(blocked, null);

            Assert.Equal(KadryDeklaracjeStatus.UnapprovedLists, result.Status);
            Assert.Null(result.ErrorCode);
            Assert.Empty(result.Declarations);
            Assert.Null(result.Advance);
            Assert.Equal((4, 2), (result.ListsCount, result.UnapprovedListsCount));
            Assert.Equal(0, result.CreatedCount + result.SkippedCount + result.FailedCount);
        }

        // ---- magazyn wyników ----

        [Fact]
        public void ResultStore_RejectsDuplicatePendingJob_ForSameDatabaseAndMonth_AndExpiresResults()
        {
            DateTimeOffset now = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
            var store = new KadryDeklaracjeResultStore(() => now);

            Assert.True(store.TryMarkPending("j1", "Nexo_Firma", 2026, 11));
            Assert.False(store.TryMarkPending("j2", "nexo_firma", 2026, 11));   // ta sama baza i miesiąc (wielkość liter bez znaczenia)
            Assert.True(store.TryMarkPending("j3", "Nexo_Firma", 2026, 10));    // inny miesiąc
            Assert.True(store.IsPending("j1"));

            store.Store(new KadryDeklaracjeResult { JobId = "j1", Status = KadryDeklaracjeStatus.Created });
            Assert.False(store.IsPending("j1"));
            Assert.True(store.TryGet("j1", out KadryDeklaracjeResult stored));
            Assert.Equal(KadryDeklaracjeStatus.Created, stored.Status);
            Assert.True(store.TryMarkPending("j4", "Nexo_Firma", 2026, 11));

            now = now + KadryDeklaracjeResultStore.ResultTtl + TimeSpan.FromSeconds(1);
            Assert.False(store.TryGet("j1", out _));
        }

        [Fact]
        public void ExtractBetweenMarkers_ReturnsJsonBetweenMarkers_OrNull()
        {
            Assert.Equal("{\"a\":1}", KadryDeklaracjeService.ExtractBetweenMarkers("log<<S>>{\"a\":1}<<E>>tail", "<<S>>", "<<E>>"));
            Assert.Null(KadryDeklaracjeService.ExtractBetweenMarkers("bez znaczników", "<<S>>", "<<E>>"));
            Assert.Null(KadryDeklaracjeService.ExtractBetweenMarkers(null, "<<S>>", "<<E>>"));
        }
    }
}
