using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using NexoBridge.Models;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Szczegoly firmy: mapowanie rodzaju umowy, skladanie sekcji list/umow/PIT-4 i ksztalt odpowiedzi JSON.
    // Bez SQL (zapytania sprawdzane na zywo w NexoBridgeKonsola --kd-* i przez endpoint).
    public class KadryFirmaSzczegolyTests
    {
        [Theory]
        [InlineData(1, 1, null, "employment")]
        [InlineData(1, null, null, "employment")]
        [InlineData(1, 2, null, "employment")]
        [InlineData(2, 2, null, "mandate")]
        [InlineData(2, 5, null, "mandate")]
        [InlineData(2, 3, null, "work")]
        [InlineData(2, 6, null, "work")]
        [InlineData(2, 4, null, "other")]
        [InlineData(2, 7, null, "other")]
        [InlineData(2, null, null, "other")]
        [InlineData(2, 100000, 15, "mandate")]
        [InlineData(2, 100123, 15, "mandate")]
        [InlineData(2, 100000, 14, "other")]
        [InlineData(2, 100000, null, "other")]
        [InlineData(2, 99999, 15, "other")]
        public void MapContractCategory_MapsTypeGroupIds(int contractType, int? groupId, int? incomeKind, string expected)
        {
            Assert.Equal(expected, KadryFirmaSzczegolyLogic.MapContractCategory(contractType, groupId, incomeKind));
        }

        [Fact]
        public void BuildContracts_CountsDistinctPersonsPerCategory()
        {
            var rows = new List<(int, string)>
            {
                (1, "employment"), (1, "employment"), (2, "employment"),
                (2, "mandate"), (3, "mandate"),
                (4, "work"),
            };

            var result = KadryFirmaSzczegolyLogic.BuildContracts(rows, totalPersons: 4);

            Assert.Equal(2, result.Employment);
            Assert.Equal(2, result.Mandate);
            Assert.Equal(1, result.Work);
            Assert.Equal(0, result.Other);
            Assert.Equal(4, result.TotalPersons);
        }

        [Fact]
        public void BuildLists_SumsAmountsAndCounts()
        {
            var rows = new[]
            {
                new KadryFirmaListRow { Number = "LP/1", Title = "Pensje", Approved = true, PayoutCount = 3, Gross = 10000.10m, Net = 7000m, ToPay = 6500m, Pit = 800m, EmployerCost = 12000m },
                new KadryFirmaListRow { Number = "LR/1", Title = "Rachunki", IsBills = true, Approved = false, BillCount = 2, Gross = 2000m, ToPay = 1800m, Pit = 100m },
            };

            var lists = KadryFirmaSzczegolyLogic.BuildLists(rows);

            Assert.Equal(2, lists.ListCount);
            Assert.Equal(1, lists.UnapprovedCount);
            Assert.Equal(3, lists.PayoutCount);
            Assert.Equal(2, lists.BillCount);
            Assert.Equal(12000.10m, lists.Gross);
            Assert.Equal(8300m, lists.ToPay);
            Assert.Equal(900m, lists.Pit);
            Assert.Equal(12000m, lists.EmployerCost);
            Assert.Equal(new[] { "payroll", "bills" }, lists.Items.Select(i => i.Kind));
            Assert.False(lists.Items[1].Approved);
        }

        [Fact]
        public void BuildLists_EmptyGivesZeros()
        {
            var lists = KadryFirmaSzczegolyLogic.BuildLists(new KadryFirmaListRow[0]);

            Assert.Equal(0, lists.ListCount);
            Assert.Equal(0m, lists.Gross);
            Assert.Empty(lists.Items);
        }

        [Fact]
        public void ChoosePit4_NoRows_DoesNotExist()
        {
            var pit = KadryFirmaSzczegolyLogic.ChoosePit4(new KadryFirmaPit4Row[0]);

            Assert.False(pit.Exists);
            Assert.Null(pit.Amount);
            Assert.False(pit.Draft);
        }

        [Fact]
        public void ChoosePit4_PrefersNewestNonDraft()
        {
            var pit = KadryFirmaSzczegolyLogic.ChoosePit4(new[]
            {
                new KadryFirmaPit4Row { Id = 1, Amount = 100m },
                new KadryFirmaPit4Row { Id = 2, Amount = 120m, Correction = true },
                new KadryFirmaPit4Row { Id = 3, Amount = 999m, Draft = true },
            });

            Assert.True(pit.Exists);
            Assert.Equal(120m, pit.Amount);
            Assert.False(pit.Draft);
            Assert.True(pit.Correction);
        }

        [Fact]
        public void ChoosePit4_OnlyDrafts_ReturnsNewestDraftFlagged()
        {
            var pit = KadryFirmaSzczegolyLogic.ChoosePit4(new[]
            {
                new KadryFirmaPit4Row { Id = 5, Amount = 50m, Draft = true },
                new KadryFirmaPit4Row { Id = 7, Amount = 70m, Draft = true },
            });

            Assert.True(pit.Exists);
            Assert.True(pit.Draft);
            Assert.Equal(70m, pit.Amount);
        }

        [Fact]
        public void Response_SerializesCamelCaseWithNullSectionsAndErrors()
        {
            var response = new KadryFirmaSzczegolyResponse
            {
                Lists = KadryFirmaSzczegolyLogic.BuildLists(new KadryFirmaListRow[0]),
            };
            response.SectionErrors["ending"] = "Nie udało się odczytać kończących się umów.";

            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            var root = doc.RootElement;

            Assert.Equal("OK", root.GetProperty("status").GetString());
            Assert.False(root.TryGetProperty("errorCode", out _));
            Assert.Equal(0, root.GetProperty("lists").GetProperty("listCount").GetInt32());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("contracts").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("ending").ValueKind);
            Assert.Equal("Nie udało się odczytać kończących się umów.", root.GetProperty("sectionErrors").GetProperty("ending").GetString());
        }
    }
}
