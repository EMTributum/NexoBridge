using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexoBridge.Models;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Odczyt "czy kadry maja prace w firmie" (tablica kadr): petla po bazach, bledy per baza, duplikaty, ksztalt JSON.
    // Bez SQL (zapytania sprawdzone w NexoBridgeKonsola --km-sql).
    public class KadryObecnoscTests
    {
        private static KadryClientDatabase Db(string nip, string name) => new KadryClientDatabase { Nip = nip, DatabaseName = name };

        private static Task<KadryObecnoscItem> Counts(KadryClientDatabase _, CancellationToken __) =>
            Task.FromResult(new KadryObecnoscItem { ZusCurrent = 1, ZusPrevious = 2, PitCurrent = 0, PitPrevious = 1, ContractPersons = 4, OwnerInsurances = 0,
                PayrollCurrent = 5, PayrollPrevious = 6, ContractsStartedCurrent = 1, ContractsStartedPrevious = 0 });

        [Fact]
        public async Task Collect_CopiesCountsAndMarksOk()
        {
            var response = await KadryObecnoscSqlService.CollectAsync(2026, 11, new[] { Db("111", "Nexo_A") }, Counts, CancellationToken.None);

            var item = Assert.Single(response.Items);
            Assert.Equal(KadryObecnoscStatus.Ok, item.Status);
            Assert.Equal("111", item.Nip);
            Assert.Equal((1, 2, 0, 1, 4, 0),
                (item.ZusCurrent.Value, item.ZusPrevious.Value, item.PitCurrent.Value, item.PitPrevious.Value, item.ContractPersons.Value, item.OwnerInsurances.Value));
            Assert.Equal((2026, 11), (response.PeriodYear, response.PeriodMonth));
        }

        [Fact]
        public async Task Collect_CopiesPayrollAndNewContractCounts()
        {
            var response = await KadryObecnoscSqlService.CollectAsync(2026, 11, new[] { Db("111", "Nexo_A") }, Counts, CancellationToken.None);

            var item = Assert.Single(response.Items);
            Assert.Equal((5, 6, 1, 0), (item.PayrollCurrent.Value, item.PayrollPrevious.Value, item.ContractsStartedCurrent.Value, item.ContractsStartedPrevious.Value));
        }

        [Fact]
        public async Task Collect_FailureOfOneDatabaseDoesNotBreakOthers()
        {
            var databases = new[] { Db("1", "Nexo_OK1"), Db("2", "Nexo_STARA"), Db("3", "Nexo_OK2") };
            Task<KadryObecnoscItem> Read(KadryClientDatabase c, CancellationToken ct) =>
                c.DatabaseName == "Nexo_STARA" ? throw new InvalidOperationException("Invalid column name 'Platnik_Id' - tajny szczegol") : Counts(c, ct);

            var response = await KadryObecnoscSqlService.CollectAsync(2026, 11, databases, Read, CancellationToken.None);

            Assert.Equal(new[] { "OK", "FAILED", "OK" }, response.Items.Select(i => i.Status).ToArray());
            var failed = response.Items[1];
            Assert.Null(failed.ZusCurrent);
            Assert.Null(failed.OwnerInsurances);
            Assert.Null(failed.PayrollCurrent);
            Assert.Null(failed.ContractsStartedPrevious);
            Assert.False(string.IsNullOrEmpty(failed.Error));
            Assert.DoesNotContain("tajny", failed.Error);   // szczegoly bledu tylko w logu
        }

        [Fact]
        public async Task Collect_InvalidDatabaseNameFailsWithoutReading()
        {
            int reads = 0;
            Task<KadryObecnoscItem> Read(KadryClientDatabase c, CancellationToken ct) { reads++; return Counts(c, ct); }

            var response = await KadryObecnoscSqlService.CollectAsync(
                2026, 11, new[] { Db("1", "master"), Db("2", null), null }, Read, CancellationToken.None);

            Assert.Equal(0, reads);
            Assert.All(response.Items, i => Assert.Equal(KadryObecnoscStatus.Failed, i.Status));
            Assert.Equal(3, response.Items.Count);
        }

        [Fact]
        public async Task Collect_ReadsDuplicateDatabaseOnce()
        {
            int reads = 0;
            Task<KadryObecnoscItem> Read(KadryClientDatabase c, CancellationToken ct) { reads++; return Counts(c, ct); }

            var response = await KadryObecnoscSqlService.CollectAsync(
                2026, 11, new[] { Db("1", "Nexo_A"), Db("1", " nexo_a ") }, Read, CancellationToken.None);

            Assert.Equal(1, reads);
            Assert.Single(response.Items);
        }

        [Fact]
        public async Task Collect_ConfigurationErrorAbortsEverything()
        {
            Task<KadryObecnoscItem> Read(KadryClientDatabase c, CancellationToken ct) => throw new KzmConfigurationException("brak konta");

            await Assert.ThrowsAsync<KzmConfigurationException>(() =>
                KadryObecnoscSqlService.CollectAsync(2026, 11, new[] { Db("1", "Nexo_A") }, Read, CancellationToken.None));
        }

        [Fact]
        public async Task Collect_CancellationAbortsEverything()
        {
            Task<KadryObecnoscItem> Read(KadryClientDatabase c, CancellationToken ct) => throw new OperationCanceledException();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                KadryObecnoscSqlService.CollectAsync(2026, 11, new[] { Db("1", "Nexo_A") }, Read, CancellationToken.None));
        }

        [Fact]
        public void Item_SerializesToCamelCaseFields()
        {
            var json = JsonSerializer.Serialize(new KadryObecnoscItem { Nip = "1", Status = "OK", ZusCurrent = 1, ContractPersons = 3 });

            Assert.Contains("\"zusCurrent\":1", json);
            Assert.Contains("\"contractPersons\":3", json);
            Assert.Contains("\"ownerInsurances\":null", json);
            Assert.Contains("\"payrollCurrent\":null", json);
            Assert.Contains("\"payrollPrevious\":null", json);
            Assert.Contains("\"contractsStartedCurrent\":null", json);
            Assert.Contains("\"contractsStartedPrevious\":null", json);
        }
    }
}
