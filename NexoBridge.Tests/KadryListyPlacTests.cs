using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NexoBridge.Models;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Logika naliczania list płac bez Sfery: zdarzenia silnika -> wynik, ostrzeżenia, "nic do naliczenia", blokada, brak Sledz.xsd.
    public class KadryListyPlacTests
    {
        private class AppLockNotAcquiredException : Exception
        {
            public AppLockNotAcquiredException() : base("blokada") { }
        }

        private static KadryListyPlacList List(int id, int payouts, int bills, string number = null)
            => new KadryListyPlacList { Id = id, Number = number ?? $"LP {id}/2026/11", PayoutCount = payouts, BillCount = bills, Gross = 100m * (payouts + bills), NetPay = 70m * (payouts + bills) };

        private static KadryListyPlacOutcome Done() => new KadryListyPlacOutcome { DataComplete = true, Executed = true };

        // ---- kolektor zdarzeń ----

        [Fact]
        public void Collector_ListEventDoesNotCountAsPayout_PersonEventDoes()
        {
            var collector = new KadryListyPlacCollector();
            collector.Add(null, null, "LP 1/2026/11", true, null);
            collector.Add("Kowalska Anna", "Umowa o pracę", "LP 1/2026/11", true, null);
            collector.Add("Nowak Jan", "Umowa zlecenie", "LR 1/2026/11", true, "");

            Assert.Equal(2, collector.Succeeded);
            Assert.Empty(collector.Failures);
        }

        [Fact]
        public void Collector_FailureKeepsGratyfikantDescription()
        {
            var collector = new KadryListyPlacCollector();
            collector.Add(" Kowalska Anna ", "Umowa o pracę", "LP 1/2026/11", false, " Brak podstawy wynagrodzenia. ");
            collector.Add("Nowak Jan", null, null, false, null);

            var failures = collector.Failures;
            Assert.Equal(2, failures.Count);
            Assert.Equal("Kowalska Anna", failures[0].Employee);
            Assert.Equal("Brak podstawy wynagrodzenia.", failures[0].Description);
            Assert.Equal("Gratyfikant nie podał opisu błędu.", failures[1].Description);
            Assert.Null(failures[1].Contract);
            Assert.Equal(0, collector.Succeeded);
        }

        [Fact]
        public void Collector_ListLevelFailureIsReportedWithoutEmployee()
        {
            var collector = new KadryListyPlacCollector();
            collector.Add(null, null, "LP 1/2026/11", false, "Nie udało się zapisać listy.");

            var failure = Assert.Single(collector.Failures);
            Assert.Null(failure.Employee);
            Assert.Equal("LP 1/2026/11", failure.List);
        }

        // ---- składanie wyniku ----

        [Fact]
        public void BuildResult_NewListsAreMarkedCreated_AndKindsAreRecognised()
        {
            var collector = new KadryListyPlacCollector();
            collector.Add("Kowalska Anna", "Umowa o pracę", "LP 6", true, null);
            collector.Add("Nowak Jan", "Umowa zlecenie", "LR 1", true, null);
            var after = new List<KadryListyPlacList> { List(1, 5, 0), List(2, 0, 3), List(7, 1, 1) };

            var result = KadryListyPlacLogic.BuildResult(Done(), new HashSet<int> { 1 }, after, collector, new string[0]);

            Assert.Equal(KadryListyPlacStatus.Created, result.Status);
            Assert.Null(result.ErrorCode);
            Assert.Equal(2, result.SucceededCount);
            Assert.False(result.Lists[0].Created);
            Assert.True(result.Lists[1].Created);
            Assert.Equal("PAYROLL", result.Lists[0].Kind);
            Assert.Equal("BILLS", result.Lists[1].Kind);
            Assert.Equal("MIXED", result.Lists[2].Kind);
        }

        [Fact]
        public void BuildResult_SomePersonsFailed_IsPartialWithFailures()
        {
            var collector = new KadryListyPlacCollector();
            collector.Add("Kowalska Anna", "Umowa o pracę", "LP 6", true, null);
            collector.Add("Nowak Jan", "Umowa o pracę", "LP 6", false, "Brak umowy w miesiącu.");

            var result = KadryListyPlacLogic.BuildResult(Done(), new HashSet<int>(), new List<KadryListyPlacList> { List(3, 1, 0) }, collector, new string[0]);

            Assert.Equal(KadryListyPlacStatus.Partial, result.Status);
            Assert.Single(result.Failures);
            Assert.Single(result.Lists);
        }

        [Fact]
        public void BuildResult_AllFailed_IsFailedWithCalculationCode()
        {
            var collector = new KadryListyPlacCollector();
            collector.Add("Nowak Jan", "Umowa o pracę", "LP 6", false, "Błąd.");

            var result = KadryListyPlacLogic.BuildResult(Done(), new HashSet<int>(), new List<KadryListyPlacList>(), collector, new string[0]);

            Assert.Equal(KadryListyPlacStatus.Failed, result.Status);
            Assert.Equal(KadryListyPlacErrorCode.CalculationFailed, result.ErrorCode);
            Assert.Single(result.Failures);
        }

        [Fact]
        public void BuildResult_DataIncomplete_WithExistingLists_IsNothingToDoAndShowsThem()
        {
            var outcome = new KadryListyPlacOutcome { DataComplete = false };
            var after = new List<KadryListyPlacList> { List(1, 4, 0), List(2, 0, 2) };

            var result = KadryListyPlacLogic.BuildResult(outcome, new HashSet<int> { 1, 2 }, after, new KadryListyPlacCollector(), new string[0]);

            Assert.Equal(KadryListyPlacStatus.NothingToDo, result.Status);
            Assert.Equal(KadryListyPlacLogic.NothingExistingMessage, result.Message);
            Assert.Equal(2, result.Lists.Count);
            Assert.All(result.Lists, l => Assert.False(l.Created));
        }

        [Fact]
        public void BuildResult_DataIncomplete_WithoutLists_ExplainsThereIsNothingToCalculate()
        {
            var result = KadryListyPlacLogic.BuildResult(
                new KadryListyPlacOutcome { DataComplete = false }, new HashSet<int>(), new List<KadryListyPlacList>(), new KadryListyPlacCollector(), new string[0]);

            Assert.Equal(KadryListyPlacStatus.NothingToDo, result.Status);
            Assert.Equal(KadryListyPlacLogic.NothingAtAllMessage, result.Message);
        }

        [Fact]
        public void BuildResult_ExecutedButNothingAppeared_IsNothingToDo()
        {
            var result = KadryListyPlacLogic.BuildResult(Done(), new HashSet<int>(), new List<KadryListyPlacList>(), new KadryListyPlacCollector(), new string[0]);

            Assert.Equal(KadryListyPlacStatus.NothingToDo, result.Status);
            Assert.Equal(KadryListyPlacLogic.NothingCreatedMessage, result.Message);
        }

        [Fact]
        public void BuildResult_WarningsAreKeptAlongsideSuccess_Deduplicated()
        {
            var collector = new KadryListyPlacCollector();
            collector.Add("Kowalska Anna", "Umowa o pracę", "LP 6", true, null);
            string warning = "Nie naliczono jeszcze wszystkich wynagrodzeń za poprzedni miesiąc.";

            var result = KadryListyPlacLogic.BuildResult(Done(), new HashSet<int>(), new List<KadryListyPlacList> { List(1, 1, 0) }, collector,
                new[] { warning, " " + warning + " ", "", null });

            Assert.Equal(KadryListyPlacStatus.Created, result.Status);
            Assert.Equal(new[] { warning }, result.Warnings);
        }

        [Fact]
        public void BuildResult_EngineError_IsFailedAndKeepsWhatWasCreated()
        {
            var outcome = new KadryListyPlacOutcome { DataComplete = true, ErrorCode = KadryListyPlacErrorCode.EngineError, ErrorMessage = "Błąd silnika." };
            var result = KadryListyPlacLogic.BuildResult(outcome, new HashSet<int>(), new List<KadryListyPlacList> { List(1, 2, 0) }, new KadryListyPlacCollector(), new string[0]);

            Assert.Equal(KadryListyPlacStatus.Failed, result.Status);
            Assert.Equal(KadryListyPlacErrorCode.EngineError, result.ErrorCode);
            Assert.True(result.Lists[0].Created);
        }

        [Fact]
        public void BuildResult_ListsUnreadableAfterRun_UsesEventsToDecide()
        {
            var collector = new KadryListyPlacCollector();
            collector.Add("Kowalska Anna", "Umowa o pracę", "LP 6", true, null);

            var result = KadryListyPlacLogic.BuildResult(Done(), new HashSet<int>(), null, collector, new[] { "Nie udało się odczytać list." });

            Assert.Equal(KadryListyPlacStatus.Created, result.Status);
            Assert.Empty(result.Lists);
        }

        // ---- błędy silnika ----

        [Fact]
        public void ClassifyEngineException_AppLockException_IsLockedWithReadableMessage()
        {
            var (code, message) = KadryListyPlacLogic.ClassifyEngineException(new AppLockNotAcquiredException());

            Assert.Equal(KadryListyPlacErrorCode.Locked, code);
            Assert.Contains("trwa teraz naliczanie wynagrodzeń", message);
        }

        [Fact]
        public void ClassifyEngineException_AppLockNestedInOtherException_IsStillLocked()
        {
            var nested = new InvalidOperationException("Nie udało się zainicjalizować", new AppLockNotAcquiredException());

            Assert.Equal(KadryListyPlacErrorCode.Locked, KadryListyPlacLogic.ClassifyEngineException(nested).Code);
        }

        [Fact]
        public void ClassifyEngineException_OtherException_IsEngineErrorWithBaseMessage()
        {
            var ex = new InvalidOperationException("zewnętrzny", new ArgumentException("rdzeń problemu"));

            var (code, message) = KadryListyPlacLogic.ClassifyEngineException(ex);

            Assert.Equal(KadryListyPlacErrorCode.EngineError, code);
            Assert.Contains("rdzeń problemu", message);
        }

        // ---- pomocnicze ----

        [Theory]
        [InlineData(3, 0, "PAYROLL")]
        [InlineData(0, 2, "BILLS")]
        [InlineData(1, 1, "MIXED")]
        [InlineData(0, 0, "EMPTY")]
        public void KindOf_FollowsListContents(int payouts, int bills, string expected)
            => Assert.Equal(expected, KadryListyPlacLogic.KindOf(payouts, bills));

        [Fact]
        public void NormalizeMessages_LimitsCountAndLength()
        {
            var many = Enumerable.Range(0, 50).Select(i => "ostrzeżenie " + i).ToList();
            Assert.Equal(KadryListyPlacLogic.MaxWarnings, KadryListyPlacLogic.NormalizeMessages(many).Count);

            string longText = new string('x', 2000);
            Assert.True(KadryListyPlacLogic.NormalizeMessages(new[] { longText })[0].Length <= KadryListyPlacLogic.MaxMessageLength + 1);
        }

        [Fact]
        public void EnsureSledzSchema_NoFileInNexoDlls_ReportsThatPath()
        {
            string baseDir = Path.Combine(Path.GetTempPath(), "lp-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(baseDir);
            try
            {
                string error = KadryListyPlacLogic.EnsureSledzSchema(baseDir);

                Assert.Contains(Path.Combine(baseDir, "NexoDLLs", "Schemas", "Sledz.xsd"), error);
                Assert.False(File.Exists(Path.Combine(baseDir, "Schemas", "Sledz.xsd")));
            }
            finally
            {
                Directory.Delete(baseDir, true);
            }
        }

        [Fact]
        public void EnsureSledzSchema_CopiesFileFromNexoDllsNextToExe()
        {
            string baseDir = Path.Combine(Path.GetTempPath(), "lp-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(baseDir, "NexoDLLs", "Schemas"));
            File.WriteAllText(Path.Combine(baseDir, "NexoDLLs", "Schemas", "Sledz.xsd"), "<x/>");
            try
            {
                Assert.Null(KadryListyPlacLogic.EnsureSledzSchema(baseDir));
                Assert.Equal("<x/>", File.ReadAllText(Path.Combine(baseDir, "Schemas", "Sledz.xsd")));

                // Drugie wywołanie: kopia już jest - nic się nie dzieje.
                Assert.Null(KadryListyPlacLogic.EnsureSledzSchema(baseDir));
            }
            finally
            {
                Directory.Delete(baseDir, true);
            }
        }

        [Fact]
        public void EnsureSledzSchema_ReplacesOutdatedCopyNextToExe()
        {
            string baseDir = Path.Combine(Path.GetTempPath(), "lp-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(baseDir, "NexoDLLs", "Schemas"));
            Directory.CreateDirectory(Path.Combine(baseDir, "Schemas"));
            File.WriteAllText(Path.Combine(baseDir, "NexoDLLs", "Schemas", "Sledz.xsd"), "<nowy/>");
            File.WriteAllText(Path.Combine(baseDir, "Schemas", "Sledz.xsd"), "<stary/>");
            try
            {
                Assert.Null(KadryListyPlacLogic.EnsureSledzSchema(baseDir));
                Assert.Equal("<nowy/>", File.ReadAllText(Path.Combine(baseDir, "Schemas", "Sledz.xsd")));
            }
            finally
            {
                Directory.Delete(baseDir, true);
            }
        }

        // ---- repozytorium zleceń: jedna firma + miesiąc naraz ----

        [Fact]
        public void ResultStore_SecondJobForSameDatabaseAndMonthIsRejectedUntilFirstFinishes()
        {
            var store = new KadryListyPlacResultStore();

            Assert.True(store.TryMarkPending("a1", "Nexo_FIRMA", 2026, 11));
            Assert.False(store.TryMarkPending("a2", "nexo_firma", 2026, 11));
            Assert.True(store.TryMarkPending("a3", "Nexo_FIRMA", 2026, 10));
            Assert.True(store.TryMarkPending("a4", "Nexo_INNA", 2026, 11));

            store.Store(new KadryListyPlacResult { JobId = "a1", Status = KadryListyPlacStatus.Created });

            Assert.False(store.IsPending("a1"));
            Assert.True(store.TryGet("a1", out var result));
            Assert.Equal(KadryListyPlacStatus.Created, result.Status);
            Assert.True(store.TryMarkPending("a5", "Nexo_FIRMA", 2026, 11));
        }

        [Fact]
        public void ResultStore_DropsResultsAfterSixHours()
        {
            DateTimeOffset now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
            var store = new KadryListyPlacResultStore(() => now);
            store.Store(new KadryListyPlacResult { JobId = "stary", Status = KadryListyPlacStatus.Created });

            now = now.AddHours(5).AddMinutes(59);
            Assert.True(store.TryGet("stary", out _));

            now = now.AddMinutes(2);
            Assert.False(store.TryGet("stary", out _));
        }

        [Fact]
        public void ResultStore_StoringNewResultPurgesExpiredOnes()
        {
            DateTimeOffset now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
            var store = new KadryListyPlacResultStore(() => now);
            store.Store(new KadryListyPlacResult { JobId = "a", Status = KadryListyPlacStatus.Created });
            now = now.AddHours(7);
            store.Store(new KadryListyPlacResult { JobId = "b", Status = KadryListyPlacStatus.Created });

            Assert.False(store.TryGet("a", out _));
            Assert.True(store.TryGet("b", out _));
        }

        [Theory]
        [InlineData("tajny-klucz", "tajny-klucz", true)]
        [InlineData("tajny-klucz", "tajny-kluc2", false)]
        [InlineData("tajny", "tajny-klucz", false)]
        [InlineData("", "tajny-klucz", false)]
        [InlineData(null, "tajny-klucz", false)]
        [InlineData("zażółć-klucz", "zażółć-klucz", true)]
        public void ApiKeyComparer_MatchesOrdinalEquality(string provided, string expected, bool equal)
            => Assert.Equal(equal, NexoBridge.Infrastructure.ApiKeyComparer.AreEqual(provided, expected));

        [Fact]
        public void ExtractBetweenMarkers_ReturnsPayloadOrNull()
        {
            Assert.Equal("{\"a\":1}", KadryListyPlacService.ExtractBetweenMarkers("szum<<{\"a\":1}>>ogon", "<<", ">>"));
            Assert.Null(KadryListyPlacService.ExtractBetweenMarkers("bez znaczników", "<<", ">>"));
            Assert.Null(KadryListyPlacService.ExtractBetweenMarkers("<<niedomkniete", "<<", ">>"));
        }

        [Fact]
        public void WorkerRequest_KeepsManualScheduleOverride()
        {
            var request = KadryListyPlacService.BuildWorkerRequest(new KadryListyPlacJob
            {
                Username = "robot",
                Password = "secret",
                DatabaseName = "Nexo_FIRMA",
                PeriodYear = 2026,
                PeriodMonth = 12,
                IgnoreCalculationSchedule = true,
            });

            Assert.True(request.IgnoreCalculationSchedule);
            Assert.Equal(2026, request.PeriodYear);
            Assert.Equal(12, request.PeriodMonth);
        }
    }
}
