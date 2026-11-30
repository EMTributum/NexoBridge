using System;
using System.Collections.Generic;
using System.Linq;
using NexoBridge.Models;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Logika zbiorczego naliczania składek ZUS właścicieli bez Sfery: wybór wpisów, pominięcie istniejących, mapowanie składników,
    // ostrzeżenie o braku podstaw, status "nic do naliczenia", składanie wyniku, magazyn wyników.
    public class KadryRozliczeniaWlTests
    {
        private static readonly DateTime MonthEnd = new DateTime(2026, 11, 30);

        private static KadryRozliczeniaWlInsurance Ins(int id, int person, string name, DateTime validFrom, int? subject = null, bool vacation = false, bool suspended = false, params KadryRozliczeniaWlBase[] bases)
            => new KadryRozliczeniaWlInsurance
            {
                Id = id, PersonId = person, PersonName = name, ValidFrom = validFrom, SubjectId = subject ?? person * 10,
                Vacation = vacation, Suspended = suspended, Bases = bases.ToList(),
            };

        private static KadryRozliczeniaWlBase Base(int type, int year, decimal value) => new KadryRozliczeniaWlBase { Type = type, ValidFrom = new DateTime(year, 1, 1), Value = value };

        private static KadryRozliczeniaWlComponent C(string name, decimal amount) => new KadryRozliczeniaWlComponent { Name = name, Amount = amount };

        // ---- wybór wpisów ----

        [Fact]
        public void SelectLatestPerPerson_TakesNewestEntryValidInMonth_PerPerson()
        {
            var all = new[]
            {
                Ins(1, 1, "Anna Kowalska", new DateTime(2020, 1, 1)),
                Ins(2, 1, "Anna Kowalska", new DateTime(2026, 3, 1)),
                Ins(3, 1, "Anna Kowalska", new DateTime(2026, 12, 1)),   // po końcu miesiąca - pomijamy
                Ins(4, 2, "Jan Nowak", new DateTime(2025, 5, 1)),
            };

            var selected = KadryRozliczeniaWlLogic.SelectLatestPerPerson(all, MonthEnd);

            Assert.Equal(new[] { 2, 4 }, selected.Select(s => s.Id).ToArray());   // kolejność wg nazwiska osoby
        }

        [Fact]
        public void SelectLatestPerPerson_SameDateTakesHigherId_AndNothingValidGivesEmpty()
        {
            var same = new[] { Ins(5, 1, "A B", new DateTime(2026, 1, 1)), Ins(9, 1, "A B", new DateTime(2026, 1, 1)) };
            Assert.Equal(9, Assert.Single(KadryRozliczeniaWlLogic.SelectLatestPerPerson(same, MonthEnd)).Id);

            var future = new[] { Ins(1, 1, "A B", new DateTime(2027, 1, 1)) };
            Assert.Empty(KadryRozliczeniaWlLogic.SelectLatestPerPerson(future, MonthEnd));
            Assert.Empty(KadryRozliczeniaWlLogic.SelectLatestPerPerson(null, MonthEnd));
        }

        // ---- pominięcie istniejących ----

        [Fact]
        public void IsAlreadyCalculated_MatchesSubjectOfHistory_NotPersonId()
        {
            var existing = new HashSet<int> { 77 };

            Assert.True(KadryRozliczeniaWlLogic.IsAlreadyCalculated(Ins(1, 1, "A B", new DateTime(2026, 1, 1), subject: 77), existing));
            // Id osoby (1) nie jest Id podmiotu - porównanie po Id osoby zdublowałoby naliczenia.
            Assert.False(KadryRozliczeniaWlLogic.IsAlreadyCalculated(Ins(1, 77, "A B", new DateTime(2026, 1, 1), subject: 12), existing));
        }

        [Fact]
        public void IsAlreadyCalculated_UnknownSubject_IsNotTreatedAsExisting()
        {
            var ins = Ins(1, 1, "A B", new DateTime(2026, 1, 1));
            ins.SubjectId = null;

            Assert.False(KadryRozliczeniaWlLogic.IsAlreadyCalculated(ins, new HashSet<int> { 10 }));
        }

        // ---- mapowanie składników ----

        [Fact]
        public void CreatedPerson_MapsComponentsByName_IgnoringPolishLettersAndCase()
        {
            var person = KadryRozliczeniaWlLogic.CreatedPerson("Anna Kowalska", new[]
            {
                C("Składka emerytalna", 1100.40m),
                C("Składka rentowa", 452.16m),
                C("Składka chorobowa", 138.47m),
                C("Składka wypadkowa", 94.38m),
                C("Składka fundusz pracy", 138.47m),
                C("Składka fundusz gwarantowanych świadczeń pracowniczych", 5.65m),
                C("Składka zdrowotna nieodliczana", 400m),
            }, social: 1785.41m, health: 400m, toPay: 2329.93m);

            Assert.Equal(KadryRozliczeniaWlPersonStatus.Created, person.Status);
            Assert.Equal(1100.40m, person.Pension);
            Assert.Equal(452.16m, person.Disability);
            Assert.Equal(138.47m, person.Sickness);
            Assert.Equal(94.38m, person.Accident);
            Assert.Equal(138.47m, person.LaborFund);
            Assert.Equal(5.65m, person.Fgsp);
            Assert.Equal(1785.41m, person.Social);   // suma społeczna pochodzi z obiektu biznesowego, nie z mapowania
            Assert.Equal(400m, person.Health);
            Assert.Equal(2329.93m, person.ToPay);
            Assert.Equal(7, person.Components.Count);
        }

        [Fact]
        public void CreatedPerson_FullFgspNameIsNotTakenForFundPracy_AndUnknownNamesAreKeptOnlyAsComponents()
        {
            var person = KadryRozliczeniaWlLogic.CreatedPerson("Jan Nowak", new[]
            {
                C("Składka fundusz gwarantowanych świadczeń pracowniczych", 5m),
                C("Składka fundusz pracy", 20m),
                C("Coś zupełnie innego", 9m),
            }, 0m, 0m, 0m);

            Assert.Equal(5m, person.Fgsp);
            Assert.Equal(20m, person.LaborFund);
            Assert.Equal(0m, person.Pension);
            Assert.Equal(3, person.Components.Count);
        }

        [Theory]
        [InlineData("  Składka  EMERYTALNA ", "skladka emerytalna")]
        [InlineData("Świadczeń żółć", "swiadczen zolc")]
        [InlineData(null, "")]
        public void Normalize_RemovesPolishLettersAndExtraSpaces(string input, string expected)
            => Assert.Equal(expected, KadryRozliczeniaWlLogic.Normalize(input));

        // ---- ostrzeżenie o braku podstaw ----

        private static KadryRozliczeniaWlPerson Created(decimal social) => KadryRozliczeniaWlLogic.CreatedPerson("Anna Kowalska", null, social, 400m, 400m + social);

        [Fact]
        public void ZeroSocialWarning_WhenSocialIsZeroAndNoBaseForYear_ReturnsAgreedText()
        {
            // Podstawy tylko z poprzednich lat - dokładnie przypadek z testu na WARSZTATOWNI.
            var ins = Ins(1, 1, "Anna Kowalska", new DateTime(2020, 1, 1), bases: new[] { Base(1, 2024, 5203.80m), Base(2, 2024, 5203.80m) });

            string warning = KadryRozliczeniaWlLogic.ZeroSocialWarning(Created(0m), ins, 2026, MonthEnd);

            Assert.Equal("Anna Kowalska: składki społeczne 0 zł – sprawdź w Nexo podstawy składek w ubezpieczeniu właściciela na 2026 (Nexo nie zgłasza ich braku)", warning);
        }

        [Fact]
        public void ZeroSocialWarning_NoBasesAtAll_Warns()
        {
            var ins = Ins(1, 1, "Anna Kowalska", new DateTime(2020, 1, 1));
            Assert.NotNull(KadryRozliczeniaWlLogic.ZeroSocialWarning(Created(0m), ins, 2026, MonthEnd));
        }

        [Fact]
        public void ZeroSocialWarning_NotWhenSocialPositive_OrBaseForYearExists_OrVacationOrSuspension_OrNotCreated()
        {
            var noBase = Ins(1, 1, "Anna Kowalska", new DateTime(2020, 1, 1));
            Assert.Null(KadryRozliczeniaWlLogic.ZeroSocialWarning(Created(100m), noBase, 2026, MonthEnd));

            var withBase = Ins(1, 1, "Anna Kowalska", new DateTime(2020, 1, 1), bases: new[] { Base(1, 2026, 5652m) });
            Assert.Null(KadryRozliczeniaWlLogic.ZeroSocialWarning(Created(0m), withBase, 2026, MonthEnd));

            var vacation = Ins(1, 1, "Anna Kowalska", new DateTime(2020, 1, 1), vacation: true);
            Assert.Null(KadryRozliczeniaWlLogic.ZeroSocialWarning(Created(0m), vacation, 2026, MonthEnd));

            var suspended = Ins(1, 1, "Anna Kowalska", new DateTime(2020, 1, 1), suspended: true);
            Assert.Null(KadryRozliczeniaWlLogic.ZeroSocialWarning(Created(0m), suspended, 2026, MonthEnd));

            Assert.Null(KadryRozliczeniaWlLogic.ZeroSocialWarning(KadryRozliczeniaWlLogic.SkippedPerson("Anna Kowalska"), noBase, 2026, MonthEnd));
            Assert.Null(KadryRozliczeniaWlLogic.ZeroSocialWarning(KadryRozliczeniaWlLogic.FailedPerson("Anna Kowalska", "x"), noBase, 2026, MonthEnd));
        }

        [Fact]
        public void HasPensionBase_OnlyEmerytalnaTypeWithPositiveValueFromTheYear()
        {
            var chorobowaOnly = Ins(1, 1, "A B", new DateTime(2020, 1, 1), bases: new[] { Base(2, 2026, 5652m) });
            Assert.False(KadryRozliczeniaWlLogic.HasPensionBase(chorobowaOnly, 2026, MonthEnd));

            var zero = Ins(1, 1, "A B", new DateTime(2020, 1, 1), bases: new[] { Base(1, 2026, 0m) });
            Assert.False(KadryRozliczeniaWlLogic.HasPensionBase(zero, 2026, MonthEnd));

            var later = Ins(1, 1, "A B", new DateTime(2020, 1, 1), bases: new[] { new KadryRozliczeniaWlBase { Type = 1, ValidFrom = new DateTime(2026, 12, 1), Value = 5000m } });
            Assert.False(KadryRozliczeniaWlLogic.HasPensionBase(later, 2026, MonthEnd));

            var ok = Ins(1, 1, "A B", new DateTime(2020, 1, 1), bases: new[] { Base(1, 2026, 5652m) });
            Assert.True(KadryRozliczeniaWlLogic.HasPensionBase(ok, 2026, MonthEnd));
        }

        [Fact]
        public void BreakdownMismatchWarning_OnlyWhenPartsDoNotAddUpToSocial()
        {
            var full = KadryRozliczeniaWlLogic.CreatedPerson("Anna Kowalska", new[] { C("Składka emerytalna", 100m), C("Składka rentowa", 50m) }, 150m, 0m, 150m);
            Assert.Null(KadryRozliczeniaWlLogic.BreakdownMismatchWarning(full));

            var unknownNames = KadryRozliczeniaWlLogic.CreatedPerson("Anna Kowalska", new[] { C("Coś innego", 150m) }, 150m, 0m, 150m);
            Assert.Contains("rozbicie składek społecznych", KadryRozliczeniaWlLogic.BreakdownMismatchWarning(unknownNames));

            Assert.Null(KadryRozliczeniaWlLogic.BreakdownMismatchWarning(Created(0m)));
            Assert.Null(KadryRozliczeniaWlLogic.BreakdownMismatchWarning(KadryRozliczeniaWlLogic.SkippedPerson("A B")));
        }

        // ---- składanie wyniku ----

        [Fact]
        public void BuildResult_NoInsurances_IsInformativeNothingToDo()
        {
            var result = KadryRozliczeniaWlLogic.BuildResult(new KadryRozliczeniaWlOutcome { NoInsurances = true }, new string[0]);

            Assert.Equal(KadryRozliczeniaWlStatus.NothingToDo, result.Status);
            Assert.Null(result.ErrorCode);
            Assert.Equal("Nic do naliczenia: brak wspólników lub osób współpracujących z ubezpieczeniem ZUS.", result.Message);
            Assert.Empty(result.People);
        }

        [Fact]
        public void BuildResult_AllExisting_IsNothingToDoWithSkippedCount()
        {
            var outcome = new KadryRozliczeniaWlOutcome();
            outcome.People.Add(KadryRozliczeniaWlLogic.SkippedPerson("Anna Kowalska"));
            outcome.People.Add(KadryRozliczeniaWlLogic.SkippedPerson("Jan Nowak"));

            var result = KadryRozliczeniaWlLogic.BuildResult(outcome, null);

            Assert.Equal(KadryRozliczeniaWlStatus.NothingToDo, result.Status);
            Assert.Equal(2, result.SkippedCount);
            Assert.Equal(0, result.CreatedCount);
            Assert.Equal(KadryRozliczeniaWlLogic.AllExistMessage, result.Message);
        }

        [Fact]
        public void BuildResult_CreatedAndSkipped_IsCreated()
        {
            var outcome = new KadryRozliczeniaWlOutcome();
            outcome.People.Add(Created(500m));
            outcome.People.Add(KadryRozliczeniaWlLogic.SkippedPerson("Jan Nowak"));

            var result = KadryRozliczeniaWlLogic.BuildResult(outcome, new[] { "ostrzeżenie", "ostrzeżenie", " " });

            Assert.Equal(KadryRozliczeniaWlStatus.Created, result.Status);
            Assert.Equal(1, result.CreatedCount);
            Assert.Equal(1, result.SkippedCount);
            Assert.Equal(new[] { "ostrzeżenie" }, result.Warnings);
        }

        [Fact]
        public void BuildResult_SomeFailed_IsPartial_AllFailed_IsFailedWithCode()
        {
            var partial = new KadryRozliczeniaWlOutcome();
            partial.People.Add(Created(500m));
            partial.People.Add(KadryRozliczeniaWlLogic.FailedPerson("Jan Nowak", "Brak podstawy."));
            var partialResult = KadryRozliczeniaWlLogic.BuildResult(partial, null);
            Assert.Equal(KadryRozliczeniaWlStatus.Partial, partialResult.Status);
            Assert.Equal(1, partialResult.FailedCount);

            var failed = new KadryRozliczeniaWlOutcome();
            failed.People.Add(KadryRozliczeniaWlLogic.SkippedPerson("Anna Kowalska"));
            failed.People.Add(KadryRozliczeniaWlLogic.FailedPerson("Jan Nowak", "Brak podstawy."));
            var failedResult = KadryRozliczeniaWlLogic.BuildResult(failed, null);
            Assert.Equal(KadryRozliczeniaWlStatus.Failed, failedResult.Status);
            Assert.Equal(KadryRozliczeniaWlErrorCode.CalculationFailed, failedResult.ErrorCode);
        }

        [Fact]
        public void BuildResult_GeneralError_IsFailedWithGivenCodeAndMessage()
        {
            var result = KadryRozliczeniaWlLogic.BuildResult(new KadryRozliczeniaWlOutcome { ErrorCode = KadryRozliczeniaWlErrorCode.LoginFailed, ErrorMessage = "Brak licencji." }, null);

            Assert.Equal(KadryRozliczeniaWlStatus.Failed, result.Status);
            Assert.Equal("LOGIN_FAILED", result.ErrorCode);
            Assert.Equal("Brak licencji.", result.Message);
        }

        [Fact]
        public void FailedPerson_TruncatesLongError()
        {
            var person = KadryRozliczeniaWlLogic.FailedPerson("A B", new string('x', 2000));
            Assert.True(person.Error.Length <= KadryRozliczeniaWlLogic.MaxMessageLength + 1);
        }

        [Fact]
        public void FormatErrors_JoinsDistinctTexts_AndHandlesNull()
        {
            Assert.Equal("", KadryRozliczeniaWlLogic.FormatErrors(null));
            Assert.Equal("a; b", KadryRozliczeniaWlLogic.FormatErrors(new object[] { "a", "a", "b", null }));
        }

        [Fact]
        public void Result_SerializesToCamelCaseJsonWithoutSensitiveFields()
        {
            var outcome = new KadryRozliczeniaWlOutcome();
            outcome.People.Add(Created(500m));
            string json = System.Text.Json.JsonSerializer.Serialize(KadryRozliczeniaWlLogic.BuildResult(outcome, null),
                new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });

            Assert.Contains("\"createdCount\":1", json);
            Assert.Contains("\"laborFund\"", json);
            Assert.DoesNotContain("pesel", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("password", json, StringComparison.OrdinalIgnoreCase);
        }

        // ---- magazyn wyników ----

        [Fact]
        public void ResultStore_RejectsDuplicatePendingJob_ForSameDatabaseAndMonth_AndExpiresResults()
        {
            var now = new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);
            var store = new KadryRozliczeniaWlResultStore(() => now);

            Assert.True(store.TryMarkPending("j1", "Nexo_FIRMA", 2026, 11));
            Assert.False(store.TryMarkPending("j2", "nexo_firma", 2026, 11));
            Assert.True(store.TryMarkPending("j3", "Nexo_FIRMA", 2026, 10));
            Assert.True(store.IsPending("j1"));

            store.Store(new KadryRozliczeniaWlResult { JobId = "j1", Status = KadryRozliczeniaWlStatus.Created });
            Assert.False(store.IsPending("j1"));
            Assert.True(store.TryGet("j1", out _));
            Assert.True(store.TryMarkPending("j4", "Nexo_FIRMA", 2026, 11));

            now = now + KadryRozliczeniaWlResultStore.ResultTtl + TimeSpan.FromSeconds(1);
            Assert.False(store.TryGet("j1", out _));
        }
    }
}
