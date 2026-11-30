using System;
using System.Collections.Generic;
using System.Linq;
using NexoBridge.Models;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Przypadki brzegowe mapowania składników z prawdziwymi nazwami rodzajów z bazy Nexo (luty 2026).
    public class KadryRozliczeniaWlEdgeTests
    {
        private static KadryRozliczeniaWlComponent C(string name, decimal amount) => new KadryRozliczeniaWlComponent { Name = name, Amount = amount };

        /// <summary>Pełny zestaw składników naliczenia tak, jak zwraca go Nexo (składki + podstawy + pozycje zdrowotne i dochodowe).</summary>
        private static List<KadryRozliczeniaWlComponent> RealFebruaryComponents() => new List<KadryRozliczeniaWlComponent>
        {
            C("Podstawa składki emerytalnej i rentowej", 5652.00m),
            C("Podstawa składki chorobowej", 5652.00m),
            C("Podstawa składki wypadkowej", 5652.00m),
            C("Podstawa składki fundusz pracy", 5652.00m),
            C("Podstawa składki fundusz gwarantowanych świadczeń pracowniczych", 5652.00m),
            C("Podstawa składki zdrowotnej", 9000.00m),
            C("Składka emerytalna", 1103.27m),
            C("Składka rentowa", 452.16m),
            C("Składka chorobowa", 138.47m),
            C("Składka wypadkowa", 94.39m),
            C("Składka fundusz pracy", 138.47m),
            C("Składka fundusz gwarantowanych świadczeń pracowniczych", 5.65m),
            C("Składka zdrowotna pomniejszająca przychód/dochód", 100m),
            C("Składka zdrowotna odliczana", 200m),
            C("Składka zdrowotna nieodliczana", 132.54m),
            C("Dochód za poprzedni miesiąc", 3000m),
            C("Przychód od początku roku", 20000m),
            C("Odliczenie od przychodu/dochodu składki zdrowotnej zapłaconej wcześniej", 50m),
        };

        [Fact]
        public void CreatedPerson_RealFebruaryData_BreakdownEqualsContributionsNotBases()
        {
            // Z BO: społeczne 1788,29, FP/FGŚP 144,12, do zapłaty 2364,95; zdrowotna 432,54.
            var person = KadryRozliczeniaWlLogic.CreatedPerson("Anna Kowalska", RealFebruaryComponents(), 1788.29m, 432.54m, 2364.95m);

            Assert.Equal(1103.27m, person.Pension);
            Assert.Equal(452.16m, person.Disability);
            Assert.Equal(138.47m, person.Sickness);
            Assert.Equal(94.39m, person.Accident);
            Assert.Equal(138.47m, person.LaborFund);
            Assert.Equal(5.65m, person.Fgsp);
            Assert.Equal(1788.29m, person.Social);
            Assert.Equal(432.54m, person.Health);
            Assert.Equal(2364.95m, person.ToPay);
            Assert.Equal(18, person.Components.Count);
        }

        [Fact]
        public void CreatedPerson_RealFebruaryData_NoMismatchWarning()
        {
            var person = KadryRozliczeniaWlLogic.CreatedPerson("Anna Kowalska", RealFebruaryComponents(), 1788.29m, 432.54m, 2364.95m);

            // 1103,27 + 452,16 + 138,47 + 94,39 = 1788,29 - rozbicie ma się zgadzać z sumą z Nexo.
            Assert.Null(KadryRozliczeniaWlLogic.BreakdownMismatchWarning(person));
        }

        [Theory]
        [InlineData("Podstawa składki emerytalnej i rentowej")]
        [InlineData("Podstawa składki chorobowej")]
        [InlineData("Podstawa składki wypadkowej")]
        [InlineData("Podstawa składki fundusz pracy")]
        [InlineData("Podstawa składki fundusz gwarantowanych świadczeń pracowniczych")]
        [InlineData("Podstawa składki zdrowotnej")]
        [InlineData("Składka zdrowotna pomniejszająca przychód/dochód")]
        [InlineData("Dochód za poprzedni miesiąc")]
        [InlineData("Przychód od początku roku")]
        [InlineData("Odliczenie od przychodu/dochodu składki zdrowotnej zapłaconej wcześniej")]
        public void CreatedPerson_BaseOrOtherNonContributionComponent_IsNotCountedAsAnyContribution(string name)
        {
            var person = KadryRozliczeniaWlLogic.CreatedPerson("A B", new[] { C(name, 5652m) }, 0m, 0m, 0m);

            Assert.Equal(0m, person.Pension + person.Disability + person.Sickness + person.Accident + person.LaborFund + person.Fgsp);
        }

        [Theory]
        [InlineData("SKŁADKA FUNDUSZ PRACY", 138.47)]
        [InlineData("składka fundusz pracy", 138.47)]
        [InlineData("SKŁADKA FUNDUSZ GWARANTOWANYCH ŚWIADCZEŃ PRACOWNICZYCH", 5.65)]
        public void CreatedPerson_UpperAndLowerCaseFpFgsp(string name, double amount)
        {
            var person = KadryRozliczeniaWlLogic.CreatedPerson("A B", new[] { C(name, (decimal)amount) }, 0m, 0m, 0m);

            if (name.ToLowerInvariant().Contains("gwarantowanych")) Assert.Equal((decimal)amount, person.Fgsp);
            else Assert.Equal((decimal)amount, person.LaborFund);
        }

        [Fact]
        public void CreatedPerson_NullComponentNameAndEmptyList_DoNotThrow()
        {
            var person = KadryRozliczeniaWlLogic.CreatedPerson("A B", new[] { C(null, 10m) }, 0m, 0m, 0m);
            Assert.Equal(0m, person.Pension);
            Assert.Single(person.Components);

            Assert.Empty(KadryRozliczeniaWlLogic.CreatedPerson("A B", new KadryRozliczeniaWlComponent[0], 0m, 0m, 0m).Components);
        }

        [Fact]
        public void BuildResult_ManyWarnings_AreCappedAndTruncated()
        {
            var outcome = new KadryRozliczeniaWlOutcome();
            outcome.People.Add(KadryRozliczeniaWlLogic.CreatedPerson("A B", null, 10m, 0m, 10m));
            var warnings = Enumerable.Range(0, 50).Select(i => i + new string((char)119, 800)).ToList();

            var result = KadryRozliczeniaWlLogic.BuildResult(outcome, warnings);

            Assert.Equal(KadryRozliczeniaWlLogic.MaxWarnings, result.Warnings.Count);
            Assert.All(result.Warnings, w => Assert.True(w.Length <= KadryRozliczeniaWlLogic.MaxMessageLength + 1));
        }

        [Fact]
        public void ZeroSocialWarning_BaseDatedAfterMonthEndInSameYear_StillWarns()
        {
            var ins = new KadryRozliczeniaWlInsurance
            {
                Id = 1, PersonId = 1, PersonName = "A B", ValidFrom = new DateTime(2020, 1, 1),
                Bases = new List<KadryRozliczeniaWlBase> { new KadryRozliczeniaWlBase { Type = 1, ValidFrom = new DateTime(2026, 12, 1), Value = 5000m } },
            };
            var person = KadryRozliczeniaWlLogic.CreatedPerson("A B", null, 0m, 0m, 0m);

            Assert.NotNull(KadryRozliczeniaWlLogic.ZeroSocialWarning(person, ins, 2026, new DateTime(2026, 11, 30)));
        }
    }
}
