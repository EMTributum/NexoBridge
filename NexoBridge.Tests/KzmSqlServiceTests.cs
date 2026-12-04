using System.Linq;
using System.Text.Json;
using NexoBridge.Models;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Kontrola zamkniecia miesiaca: parsowanie pol V7M, skladanie pol UE i ksztalt JSON odpowiedzi. Bez SQL
    // (zapytania sprawdzone w NexoBridgeKonsola --kzm).
    public class KzmSqlServiceTests
    {
        [Theory]
        [InlineData(null, 0)]
        [InlineData("", 0)]
        [InlineData("  ", 0)]
        [InlineData("0", 0)]
        [InlineData("0,00", 0)]
        [InlineData("1234,50", 1234.50)]
        [InlineData("1 234,50", 1234.50)]
        [InlineData("1 234,50", 1234.50)]
        [InlineData("-15,5", -15.5)]
        [InlineData("abc", 0)]
        public void ParseAmount_ReadsPolishDecimalText(string text, double expected)
        {
            Assert.Equal((decimal)expected, KzmSqlService.ParseAmount(text));
        }

        [Fact]
        public void BuildEuFields_ReturnsAllFourFieldsWithMissingAsZero()
        {
            var fields = KzmSqlService.BuildEuFields(new[] { ("21", "100,00"), ("12", "0") });

            Assert.Equal(new[] { "12", "21", "23", "29" }, fields.Select(f => f.Number).ToArray());
            Assert.Equal(new[] { 0m, 100m, 0m, 0m }, fields.Select(f => f.Value).ToArray());
        }

        [Fact]
        public void BuildEuFields_IgnoresForeignNumbers()
        {
            var fields = KzmSqlService.BuildEuFields(new[] { ("10", "999"), ("23", "5") });

            Assert.Equal(5m, fields.Single(f => f.Number == "23").Value);
            Assert.DoesNotContain(fields, f => f.Number == "10");
        }

        [Theory]
        [InlineData("Nexo_Firma", true)]
        [InlineData("nexo_firma", true)]
        [InlineData("master", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IsValidDatabaseName_AcceptsOnlyNexoDatabases(string name, bool expected)
        {
            Assert.Equal(expected, KzmSqlService.IsValidDatabaseName(name));
        }

        [Fact]
        public void Response_SerializesCamelCaseContract()
        {
            var response = new KzmReadResponse { PeriodYear = 2026, PeriodMonth = 10 };
            response.Items.Add(new KzmClientResult
            {
                Nip = "1234567890",
                DatabaseName = "Nexo_Firma",
                Status = KzmStatus.Ok,
                VatMethod = 4,
                LegalFormCode = 1,
                Cit8eDeclarationsPrevious12Months = 3,
                EuFields = null,
                Declarations = { new KzmDeclaration { Id = 7, Name = "V7K", IsDraft = true, SentAt = "2026-11-14T10:20:00" } },
                PitForms = { new KzmPitForm { Form = 3, Quarterly = true } },
            });

            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(response));
            var item = doc.RootElement.GetProperty("items")[0];

            Assert.Equal(2026, doc.RootElement.GetProperty("periodYear").GetInt32());
            Assert.Equal("OK", item.GetProperty("status").GetString());
            Assert.Equal(4, item.GetProperty("vatMethod").GetInt32());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, item.GetProperty("euFields").ValueKind);
            Assert.True(item.GetProperty("declarations")[0].GetProperty("isDraft").GetBoolean());
            Assert.Equal("2026-11-14T10:20:00", item.GetProperty("declarations")[0].GetProperty("sentAt").GetString());
            Assert.Equal(3, item.GetProperty("pitForms")[0].GetProperty("form").GetInt32());
            Assert.True(item.GetProperty("pitForms")[0].GetProperty("quarterly").GetBoolean());
            Assert.Equal(0, item.GetProperty("citDeclarationsPrevious12Months").GetInt32());
            Assert.Equal(3, item.GetProperty("cit8eDeclarationsPrevious12Months").GetInt32());
            Assert.Equal(1, item.GetProperty("legalFormCode").GetInt32());
        }
    }
}
