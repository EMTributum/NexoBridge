using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using NexoBridge.Models;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Przypadki brzegowe naliczania list płac po stronie NexoBridge: składanie wyniku, równoległe zlecenia, kontrakt JSON z panelem.
    // Bez Sfery i bez baz nexo (czysta logika w pamięci).
    public class KadryListyPlacEdgeTests
    {
        private class AppLockException : Exception { public AppLockException() : base("blokada") { } }
        private class SomethingLockNotAcquired : Exception { public SomethingLockNotAcquired() : base("x") { } }
        private class UnlockedException : Exception { public UnlockedException() : base("zwykły") { } }

        private static KadryListyPlacList L(int id, int payouts, int bills)
            => new KadryListyPlacList { Id = id, Number = $"LP {id}", PayoutCount = payouts, BillCount = bills };

        private static KadryListyPlacOutcome Done() => new KadryListyPlacOutcome { DataComplete = true, Executed = true };

        // ---- BuildResult: kolejność decyzji ----

        [Fact]
        public void BuildResult_ErrorCodeWinsOverDataIncomplete()
        {
            var outcome = new KadryListyPlacOutcome { DataComplete = false, ErrorCode = KadryListyPlacErrorCode.Locked, ErrorMessage = "zajęte" };

            var result = KadryListyPlacLogic.BuildResult(outcome, new HashSet<int>(), new List<KadryListyPlacList>(), new KadryListyPlacCollector(), null);

            Assert.Equal(KadryListyPlacStatus.Failed, result.Status);
            Assert.Equal(KadryListyPlacErrorCode.Locked, result.ErrorCode);
            Assert.Equal("zajęte", result.Message);
        }

        [Fact]
        public void BuildResult_NullWarningsAndEmptyCollector_DoNotThrow()
        {
            var result = KadryListyPlacLogic.BuildResult(Done(), new HashSet<int>(), new List<KadryListyPlacList>(), new KadryListyPlacCollector(), null);

            Assert.Empty(result.Warnings);
            Assert.Equal(KadryListyPlacStatus.NothingToDo, result.Status);
        }

        [Fact]
        public void BuildResult_ListsUnreadable_NothingHappened_IsNothingToDoWithoutExistingListsMessage()
        {
            var result = KadryListyPlacLogic.BuildResult(Done(), new HashSet<int>(), null, new KadryListyPlacCollector(), new[] { "nie udało się odczytać" });

            Assert.Equal(KadryListyPlacStatus.NothingToDo, result.Status);
            Assert.Equal(KadryListyPlacLogic.NothingCreatedMessage, result.Message);
            Assert.Empty(result.Lists);
            Assert.Single(result.Warnings);
        }

        [Fact]
        public void BuildResult_ListsUnreadable_SomeFailuresAndSomeSuccess_IsPartial()
        {
            var collector = new KadryListyPlacCollector();
            collector.Add("Kowalska Anna", "UoP", "LP 1", true, null);
            collector.Add("Nowak Jan", "UoP", "LP 1", false, "Błąd");

            var result = KadryListyPlacLogic.BuildResult(Done(), new HashSet<int>(), null, collector, null);

            Assert.Equal(KadryListyPlacStatus.Partial, result.Status);
        }

        [Fact]
        public void BuildResult_ListsUnreadable_OnlyFailures_IsFailedCalculation()
        {
            var collector = new KadryListyPlacCollector();
            collector.Add("Nowak Jan", "UoP", "LP 1", false, "Błąd");

            var result = KadryListyPlacLogic.BuildResult(Done(), new HashSet<int>(), null, collector, null);

            Assert.Equal(KadryListyPlacStatus.Failed, result.Status);
            Assert.Equal(KadryListyPlacErrorCode.CalculationFailed, result.ErrorCode);
        }

        [Fact]
        public void BuildResult_OnlyPreExistingListsAndOnlyFailures_IsFailedNotPartial()
        {
            var collector = new KadryListyPlacCollector();
            collector.Add("Nowak Jan", "UoP", "LP 1", false, "Błąd");

            var result = KadryListyPlacLogic.BuildResult(Done(), new HashSet<int> { 1 }, new List<KadryListyPlacList> { L(1, 3, 0) }, collector, null);

            Assert.Equal(KadryListyPlacStatus.Failed, result.Status);
            Assert.False(result.Lists[0].Created);
        }

        [Fact]
        public void BuildResult_EmptyListCreated_IsRecognisedAsEmptyKind()
        {
            var result = KadryListyPlacLogic.BuildResult(Done(), new HashSet<int>(), new List<KadryListyPlacList> { L(5, 0, 0) }, new KadryListyPlacCollector(), null);

            Assert.Equal(KadryListyPlacStatus.Created, result.Status);
            Assert.Equal("EMPTY", result.Lists[0].Kind);
        }

        [Fact]
        public void BuildResult_ListLevelFailureWithoutAnyPayout_IsNotPartialWhenNothingCreated()
        {
            var collector = new KadryListyPlacCollector();
            collector.Add(null, null, "LP 1", false, "Nie zapisano listy");

            var result = KadryListyPlacLogic.BuildResult(Done(), new HashSet<int>(), new List<KadryListyPlacList>(), collector, null);

            Assert.Equal(KadryListyPlacStatus.Failed, result.Status);
            Assert.Null(result.Failures[0].Employee);
        }

        [Fact]
        public void BuildResult_ExistingListsKeepApprovedFlag_AndAreNeverMarkedCreated()
        {
            var approved = L(1, 2, 0);
            approved.Approved = true;

            var result = KadryListyPlacLogic.BuildResult(
                new KadryListyPlacOutcome { DataComplete = false }, new HashSet<int> { 1 }, new List<KadryListyPlacList> { approved }, new KadryListyPlacCollector(), null);

            Assert.True(result.Lists[0].Approved);
            Assert.False(result.Lists[0].Created);
        }

        // ---- kolektor ----

        [Fact]
        public void Collector_IsThreadSafe_AndFailuresIsASnapshot()
        {
            var collector = new KadryListyPlacCollector();
            Parallel.For(0, 200, i =>
            {
                collector.Add($"Osoba {i}", "UoP", "LP 1", i % 2 == 0, i % 2 == 0 ? null : "błąd");
            });

            Assert.Equal(100, collector.Succeeded);
            var snapshot = collector.Failures;
            Assert.Equal(100, snapshot.Count);
            snapshot.Clear();
            Assert.Equal(100, collector.Failures.Count);
        }

        [Fact]
        public void Collector_WhitespaceEmployeeSuccess_IsNotCountedAsPayout()
        {
            var collector = new KadryListyPlacCollector();
            collector.Add("   ", null, "LP 1", true, null);

            Assert.Equal(0, collector.Succeeded);
        }

        // ---- błędy silnika / blokada ----

        [Theory]
        [InlineData(typeof(AppLockException))]
        [InlineData(typeof(SomethingLockNotAcquired))]
        public void IsLockException_RecognisesLockByTypeName(Type type)
        {
            Assert.True(KadryListyPlacLogic.IsLockException((Exception)Activator.CreateInstance(type)));
        }

        [Fact]
        public void IsLockException_PlainAndNullExceptionsAreNotLocks()
        {
            Assert.False(KadryListyPlacLogic.IsLockException(new UnlockedException()));
            Assert.False(KadryListyPlacLogic.IsLockException(null));
        }

        [Fact]
        public void ClassifyEngineException_LongMessageIsTruncated_ForJsonbAndUi()
        {
            var (code, message) = KadryListyPlacLogic.ClassifyEngineException(new InvalidOperationException(new string('x', 5000)));

            Assert.Equal(KadryListyPlacErrorCode.EngineError, code);
            Assert.True(message.Length < KadryListyPlacLogic.MaxMessageLength + 120);
        }

        [Fact]
        public void MissingSchemaMessage_NamesEveryMissingFile()
        {
            string message = KadryListyPlacLogic.MissingSchemaMessage(new[] { @"C:\a\Schemas\Sledz.xsd", @"C:\b\Schemas\Sledz.xsd" });

            Assert.Contains(@"C:\a\Schemas\Sledz.xsd", message);
            Assert.Contains(@"C:\b\Schemas\Sledz.xsd", message);
        }

        [Fact]
        public void MissingSchemaFiles_NoDirectories_ReturnsEmpty()
        {
            Assert.Empty(KadryListyPlacLogic.MissingSchemaFiles(new string[0]));
            Assert.Empty(KadryListyPlacLogic.MissingSchemaFiles(new string[] { null, "  " }));
        }

        [Fact]
        public void Truncate_Boundaries()
        {
            Assert.Null(KadryListyPlacLogic.Truncate(null, 5));
            Assert.Equal("", KadryListyPlacLogic.Truncate("", 5));
            Assert.Equal("12345", KadryListyPlacLogic.Truncate("12345", 5));
            Assert.Equal("12345…", KadryListyPlacLogic.Truncate("123456", 5));
        }

        [Fact]
        public void NormalizeMessages_NullInput_IsEmpty_AndOrderIsKept()
        {
            Assert.Empty(KadryListyPlacLogic.NormalizeMessages(null));
            Assert.Equal(new[] { "b", "a" }, KadryListyPlacLogic.NormalizeMessages(new[] { "b", "a", "b" }));
        }

        // ---- równoległe zlecenia (jedna firma + miesiąc) ----

        [Fact]
        public void ResultStore_ManyParallelJobsForSameKey_ExactlyOneWins()
        {
            var store = new KadryListyPlacResultStore();
            int winners = 0;

            Parallel.For(0, 64, i =>
            {
                if (store.TryMarkPending($"job{i}", "Nexo_FIRMA", 2026, 11))
                {
                    System.Threading.Interlocked.Increment(ref winners);
                }
            });

            Assert.Equal(1, winners);
        }

        [Fact]
        public void ResultStore_ParallelJobsForDifferentFirmsOrMonths_AllAccepted()
        {
            var store = new KadryListyPlacResultStore();
            var accepted = new System.Collections.Concurrent.ConcurrentBag<bool>();

            Parallel.For(0, 24, i => accepted.Add(store.TryMarkPending($"job{i}", $"Nexo_F{i % 4}", 2026, 1 + i / 4)));

            Assert.All(accepted, Assert.True);
        }

        [Fact]
        public void ResultStore_KeyIsCaseAndWhitespaceInsensitive_ButMonthSensitive()
        {
            Assert.Equal(KadryListyPlacResultStore.KeyOf("Nexo_A", 2026, 11), KadryListyPlacResultStore.KeyOf("  nexo_a ", 2026, 11));
            Assert.NotEqual(KadryListyPlacResultStore.KeyOf("Nexo_A", 2026, 11), KadryListyPlacResultStore.KeyOf("Nexo_A", 2026, 10));
            Assert.NotEqual(KadryListyPlacResultStore.KeyOf("Nexo_A", 2026, 1), KadryListyPlacResultStore.KeyOf("Nexo_A", 2025, 1));
        }

        [Fact]
        public void ResultStore_UnknownJobIsNeitherPendingNorFinished_AndFailedResultAlsoUnblocks()
        {
            var store = new KadryListyPlacResultStore();

            Assert.False(store.IsPending("brak"));
            Assert.False(store.TryGet("brak", out _));

            Assert.True(store.TryMarkPending("a", "Nexo_X", 2026, 11));
            store.Store(new KadryListyPlacResult { JobId = "a", Status = KadryListyPlacStatus.Failed, ErrorCode = KadryListyPlacErrorCode.WorkerError });

            Assert.True(store.TryGet("a", out var r));
            Assert.Equal(KadryListyPlacErrorCode.WorkerError, r.ErrorCode);
            Assert.True(store.TryMarkPending("b", "Nexo_X", 2026, 11));
        }

        [Fact]
        public void ResultStore_NullDatabaseName_DoesNotThrow()
        {
            var store = new KadryListyPlacResultStore();

            Assert.True(store.TryMarkPending("a", null, 2026, 11));
            Assert.False(store.TryMarkPending("b", null, 2026, 11));
        }

        // ---- znaczniki stdout procesu potomnego ----

        [Fact]
        public void ExtractBetweenMarkers_UsesFirstPairAndIgnoresNoiseAround()
        {
            Assert.Equal("{\"a\":1}", KadryListyPlacService.ExtractBetweenMarkers("log\n<<{\"a\":1}>> reszta <<{\"b\":2}>>", "<<", ">>"));
            Assert.Equal("", KadryListyPlacService.ExtractBetweenMarkers("<<>>", "<<", ">>"));
            Assert.Null(KadryListyPlacService.ExtractBetweenMarkers("", "<<", ">>"));
            Assert.Null(KadryListyPlacService.ExtractBetweenMarkers(null, "<<", ">>"));
            Assert.Null(KadryListyPlacService.ExtractBetweenMarkers(">>przed<<", "<<", ">>"));
        }

        [Fact]
        public void WorkerTimeout_IsShorterThanPanelPollTimeout()
        {
            // Panel czeka do 20 min (POLL_TIMEOUT_SECONDS w src/domain/kadry_listy_plac.py), most zabija proces po 15 min.
            Assert.True(KadryListyPlacService.WorkerTimeout < TimeSpan.FromMinutes(20));
            Assert.Equal(TimeSpan.FromMinutes(15), KadryListyPlacService.WorkerTimeout);
        }

        // ---- kontrakt JSON z panelem (klasyfikator czyta camelCase) ----

        [Fact]
        public void ResultJson_UsesCamelCaseFieldsExpectedByPanel_AndHidesInternalId()
        {
            var result = new KadryListyPlacResult
            {
                JobId = "ab12cd34",
                Status = KadryListyPlacStatus.Partial,
                SucceededCount = 2,
                Lists = new List<KadryListyPlacList>
                {
                    new KadryListyPlacList
                    {
                        Id = 77, Number = "LP 1/2026/11", Title = "Lista płac", Definition = "Lista płac", Kind = "PAYROLL", Created = true, Approved = false,
                        PayoutCount = 2, BillCount = 0, Gross = 1000.5m, NetPay = 700.25m,
                        People = new List<KadryListyPlacPerson> { new KadryListyPlacPerson { Name = "Kowalska Anna", Gross = 1000.5m, NetPay = 700.25m } },
                    },
                },
                Failures = new List<KadryListyPlacFailure> { new KadryListyPlacFailure { Employee = "Nowak Jan", Contract = "UoP", List = "LP 1", Description = "Błąd" } },
                Warnings = new List<string> { "uwaga" },
            };

            string json = JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            foreach (string name in new[] { "jobId", "status", "errorCode", "message", "succeededCount", "lists", "failures", "warnings" })
            {
                Assert.True(root.TryGetProperty(name, out _), $"brak pola {name}");
            }

            JsonElement list = root.GetProperty("lists")[0];
            foreach (string name in new[] { "number", "title", "definition", "kind", "created", "approved", "payoutCount", "billCount", "gross", "netPay", "people" })
            {
                Assert.True(list.TryGetProperty(name, out _), $"brak pola listy {name}");
            }

            Assert.False(list.TryGetProperty("id", out _));
            JsonElement person = list.GetProperty("people")[0];
            Assert.Equal("Kowalska Anna", person.GetProperty("name").GetString());
            Assert.Equal(700.25m, person.GetProperty("netPay").GetDecimal());

            JsonElement failure = root.GetProperty("failures")[0];
            foreach (string name in new[] { "employee", "contract", "list", "description" })
            {
                Assert.True(failure.TryGetProperty(name, out _), $"brak pola błędu {name}");
            }

            Assert.Equal("PARTIAL", root.GetProperty("status").GetString());
        }

        [Fact]
        public void ResultJson_NeverContainsPeselOrAddressFields()
        {
            string json = JsonSerializer.Serialize(new KadryListyPlacResult { Lists = new List<KadryListyPlacList> { L(1, 1, 0) } }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

            Assert.DoesNotContain("pesel", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("adres", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("address", json, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void JobRequestJson_FromPanel_BindsAllFields()
        {
            const string body = "{\"databaseName\":\"Nexo_FIRMA A\",\"username\":\"robot\",\"password\":\"tajne\",\"periodYear\":2026,\"periodMonth\":11}";

            var job = JsonSerializer.Deserialize<KadryListyPlacJob>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));

            Assert.Equal("Nexo_FIRMA A", job.DatabaseName);
            Assert.Equal("robot", job.Username);
            Assert.Equal("tajne", job.Password);
            Assert.Equal(2026, job.PeriodYear);
            Assert.Equal(11, job.PeriodMonth);
        }

        [Fact]
        public void ResultFromWorker_RoundTripsThroughParentDeserialisation()
        {
            var result = new KadryListyPlacResult { Status = KadryListyPlacStatus.Created, SucceededCount = 1, Lists = new List<KadryListyPlacList> { L(1, 1, 0) } };
            string childJson = JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

            var parsed = JsonSerializer.Deserialize<KadryListyPlacResult>(childJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            Assert.Equal(KadryListyPlacStatus.Created, parsed.Status);
            Assert.Equal("LP 1", parsed.Lists[0].Number);
            Assert.Equal(1, parsed.Lists[0].PayoutCount);
        }
    }
}
